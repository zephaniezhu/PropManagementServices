using System.Security.Claims;
using System.Text.Json;
using AiService.Api.Infrastructure;
using AiService.Business;
using AiService.Business.Spend;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace AiService.Tests;

/// <summary>The HTTP half of the monthly limit: which endpoints it applies to and what a refusal looks like.</summary>
public class SpendLimitMiddlewareTests
{
    private static readonly DateTimeOffset MidMonth = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(HttpContext Context, bool Reached)> RunAsync(
        FakeAiRequestLogRepository ledger, AiRateLimitGroup? group)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "ava")], "test")),
        };
        context.Response.Body = new MemoryStream();

        if (group is not null)
        {
            context.SetEndpoint(new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(new AiRateLimitAttribute(group.Value)),
                "test-endpoint"));
        }

        var guard = SpendGuards.Create(ledger, SpendGuards.Options(), new MutableTimeProvider(MidMonth));
        var reached = false;
        var middleware = new SpendLimitMiddleware(_ => { reached = true; return Task.CompletedTask; }, guard);

        await middleware.InvokeAsync(context);

        context.Response.Body.Position = 0;
        return (context, reached);
    }

    private static async Task<JsonElement> ErrorAsync(HttpContext context) =>
        (await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body)).GetProperty("error");

    [Fact]
    public async Task An_unmarked_endpoint_is_not_checked()
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 999.0 } };

        var (_, reached) = await RunAsync(ledger, group: null);

        Assert.True(reached);
        Assert.Equal(0, ledger.Reads);
    }

    [Theory]
    [InlineData(AiRateLimitGroup.Assistant)]
    [InlineData(AiRateLimitGroup.DealQa)]
    public async Task Under_the_limit_the_request_goes_through(AiRateLimitGroup group)
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 1.0 } };

        var (context, reached) = await RunAsync(ledger, group);

        Assert.True(reached);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(AiRateLimitGroup.Assistant)]
    [InlineData(AiRateLimitGroup.DealQa)]
    public async Task Over_the_limit_is_a_429_that_says_when_the_month_resets(AiRateLimitGroup group)
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 20.01 } };

        var (context, reached) = await RunAsync(ledger, group);

        Assert.False(reached);
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        // 16 days 12 hours until 2027-01-01T00:00Z.
        Assert.Equal(((long)TimeSpan.FromHours(16 * 24 + 12).TotalSeconds).ToString(),
            context.Response.Headers.RetryAfter.ToString());
        Assert.Equal(ErrorCodes.AiBudgetExhausted, (await ErrorAsync(context)).GetProperty("code").GetString());
    }

    /// <summary>OpenAI spend does not block the Claude endpoints.</summary>
    [Fact]
    public async Task Spend_on_the_other_provider_does_not_block_these_endpoints()
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["rationale-default"] = 50.0 } };

        var (_, reached) = await RunAsync(ledger, AiRateLimitGroup.Assistant);

        Assert.True(reached);
    }

    [Fact]
    public async Task An_unreadable_ledger_is_a_short_retry_not_a_budget_message()
    {
        var ledger = new FakeAiRequestLogRepository { Failure = new TimeoutException() };

        var (context, reached) = await RunAsync(ledger, AiRateLimitGroup.DealQa);

        Assert.False(reached);
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Equal("30", context.Response.Headers.RetryAfter.ToString());
        Assert.Equal(ErrorCodes.RateLimited, (await ErrorAsync(context)).GetProperty("code").GetString());
    }
}

/// <summary>The off switches are for laptops; production must not start with either one off.</summary>
public class ProductionSafetyTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "ai-service";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public void Production_with_both_limits_on_starts() =>
        ProductionSafety.Validate(new Env(Environments.Production), new RateLimitOptions(), new SpendLimitOptions());

    [Fact]
    public void Production_with_rate_limiting_off_refuses_to_start()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ProductionSafety.Validate(
            new Env(Environments.Production), new RateLimitOptions { Enabled = false }, new SpendLimitOptions()));

        Assert.Contains("RateLimit:Enabled", ex.Message);
    }

    [Fact]
    public void Production_with_the_spend_limit_off_refuses_to_start()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ProductionSafety.Validate(
            new Env(Environments.Production), new RateLimitOptions(), new SpendLimitOptions { Enabled = false }));

        Assert.Contains("SpendLimit:Enabled", ex.Message);
    }

    [Fact]
    public void Development_may_run_with_both_off() =>
        ProductionSafety.Validate(
            new Env(Environments.Development),
            new RateLimitOptions { Enabled = false },
            new SpendLimitOptions { Enabled = false });
}
