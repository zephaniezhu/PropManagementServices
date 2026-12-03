using AiService.Business.Spend;
using Xunit;

namespace AiService.Tests;

/// <summary>
/// The monthly limit itself: what counts against which provider, when the month starts and
/// ends, how long a total is reused, and what happens when the ledger cannot be read.
/// </summary>
public class SpendGuardTests
{
    private static readonly DateTimeOffset MidMonth = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Under_the_limit_is_allowed_and_reports_what_was_spent()
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 12.5 } };
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(), new MutableTimeProvider(MidMonth));

        var check = await guard.CheckAsync(AiProvider.Anthropic);

        Assert.True(check.Allowed);
        Assert.Equal(12.5, check.SpentUsd);
        Assert.Equal(20, check.LimitUsd);
    }

    [Fact]
    public async Task Reaching_the_limit_refuses_until_the_first_of_next_month()
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 20.0 } };
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(), new MutableTimeProvider(MidMonth));

        var check = await guard.CheckAsync(AiProvider.Anthropic);

        Assert.False(check.Allowed);
        Assert.False(check.LedgerUnavailable);
        var reset = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(reset - MidMonth, check.RetryAfter);
    }

    /// <summary>
    /// The two providers have separate limits, so spend on one must not count against the
    /// other. Claude rows are recognised by model id; everything else is a LiteLLM route.
    /// </summary>
    [Fact]
    public async Task Each_provider_is_counted_against_its_own_limit()
    {
        var ledger = new FakeAiRequestLogRepository
        {
            CostByModel =
            {
                ["claude-sonnet-5"] = 15.0,
                ["claude-haiku-4-5"] = 6.0,
                ["rationale-default"] = 0.25,
            },
        };
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(), new MutableTimeProvider(MidMonth));

        var anthropic = await guard.CheckAsync(AiProvider.Anthropic);
        var openAi = await guard.CheckAsync(AiProvider.OpenAi);

        Assert.False(anthropic.Allowed);
        Assert.Equal(21.0, anthropic.SpentUsd);
        Assert.True(openAi.Allowed);
        Assert.Equal(0.25, openAi.SpentUsd);
    }

    [Theory]
    [InlineData("claude-sonnet-5", AiProvider.Anthropic)]
    [InlineData("Claude-Opus-5", AiProvider.Anthropic)]
    [InlineData("rationale-default", AiProvider.OpenAi)]
    [InlineData("gpt-4o-mini", AiProvider.OpenAi)]
    public void Models_map_to_the_provider_that_bills_them(string model, AiProvider expected) =>
        Assert.Equal(expected, SpendGuard.ProviderOf(model));

    [Fact]
    public async Task Only_this_calendar_month_in_UTC_is_counted()
    {
        var ledger = new FakeAiRequestLogRepository();
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(), new MutableTimeProvider(MidMonth));

        await guard.CheckAsync(AiProvider.Anthropic);

        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), ledger.LastSince);
        Assert.Equal(DateTimeKind.Utc, ledger.LastSince!.Value.Kind);
    }

    [Fact]
    public async Task A_total_is_reused_inside_the_cache_window_and_reread_after_it()
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 5.0 } };
        var clock = new MutableTimeProvider(MidMonth);
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(cacheSeconds: 30), clock);

        await guard.CheckAsync(AiProvider.Anthropic);
        clock.Now = MidMonth.AddSeconds(29);
        await guard.CheckAsync(AiProvider.Anthropic);
        await guard.CheckAsync(AiProvider.OpenAi);
        Assert.Equal(1, ledger.Reads);

        ledger.CostByModel["claude-sonnet-5"] = 25.0;
        clock.Now = MidMonth.AddSeconds(31);
        var check = await guard.CheckAsync(AiProvider.Anthropic);

        Assert.Equal(2, ledger.Reads);
        Assert.False(check.Allowed);
    }

    /// <summary>
    /// The turn of the month must reset the limit at once, not up to a cache window later:
    /// a total cached at 23:59:50 on the 31st belongs to the old month.
    /// </summary>
    [Fact]
    public async Task A_new_month_rereads_the_ledger_even_inside_the_cache_window()
    {
        var endOfMonth = new DateTimeOffset(2026, 12, 31, 23, 59, 50, TimeSpan.Zero);
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 20.0 } };
        var clock = new MutableTimeProvider(endOfMonth);
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(cacheSeconds: 30), clock);

        Assert.False((await guard.CheckAsync(AiProvider.Anthropic)).Allowed);

        ledger.CostByModel.Clear();
        clock.Now = endOfMonth.AddSeconds(15);
        var check = await guard.CheckAsync(AiProvider.Anthropic);

        Assert.True(check.Allowed);
        Assert.Equal(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc), ledger.LastSince);
    }

    [Fact]
    public async Task An_unreadable_ledger_refuses_rather_than_guessing()
    {
        var ledger = new FakeAiRequestLogRepository { Failure = new InvalidOperationException("db down") };
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(), new MutableTimeProvider(MidMonth));

        var check = await guard.CheckAsync(AiProvider.Anthropic);

        Assert.False(check.Allowed);
        Assert.True(check.LedgerUnavailable);
        Assert.Equal(TimeSpan.FromSeconds(30), check.RetryAfter);
    }

    /// <summary>A failure is not cached: the next request after the database recovers is allowed.</summary>
    [Fact]
    public async Task Recovery_from_a_ledger_outage_is_immediate()
    {
        var ledger = new FakeAiRequestLogRepository { Failure = new InvalidOperationException("db down") };
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(), new MutableTimeProvider(MidMonth));
        await guard.CheckAsync(AiProvider.Anthropic);

        ledger.Failure = null;

        Assert.True((await guard.CheckAsync(AiProvider.Anthropic)).Allowed);
    }

    [Fact]
    public async Task Switched_off_it_allows_everything_without_reading_the_ledger()
    {
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["claude-sonnet-5"] = 999.0 } };
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(enabled: false), new MutableTimeProvider(MidMonth));

        Assert.True((await guard.CheckAsync(AiProvider.Anthropic)).Allowed);
        Assert.Equal(0, ledger.Reads);
    }

    /// <summary>A limit of zero is how AI spend is paused without a deploy of new code.</summary>
    [Fact]
    public async Task A_zero_limit_pauses_the_provider()
    {
        var ledger = new FakeAiRequestLogRepository();
        var guard = SpendGuards.Create(ledger, SpendGuards.Options(anthropic: 0), new MutableTimeProvider(MidMonth));

        Assert.False((await guard.CheckAsync(AiProvider.Anthropic)).Allowed);
    }
}
