using AiService.Business;
using AiService.Business.Spend;

namespace AiService.Api.Infrastructure;

/// <summary>
/// Refuses requests to endpoints marked with <see cref="AiRateLimitAttribute"/> once their
/// provider's monthly spend limit is reached.
///
/// <para>Uses the same attribute as the rate limiter, so an endpoint that spends money is
/// declared once and picks up both. It runs <em>before</em> the rate limiter: a request
/// refused for budget should not also spend one of the user's window permits.</para>
///
/// <para>Like the rate limiter, it runs before MVC, so the assistant's SSE stream has not
/// started and the status line can still be a 429.</para>
/// </summary>
public class SpendLimitMiddleware(RequestDelegate next, SpendGuard guard)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var group = context.GetEndpoint()?.Metadata.GetMetadata<AiRateLimitAttribute>()?.Group;
        if (group is null)
        {
            await next(context);
            return;
        }

        var check = await guard.CheckAsync(ProviderFor(group.Value), context.RequestAborted);
        if (!check.Allowed)
        {
            await RefuseAsync(context, check);
            return;
        }

        await next(context);
    }

    /// <summary>
    /// Both endpoints that spend money today call Claude. A switch rather than a constant so
    /// that adding a group forces a decision about which budget it spends from.
    /// </summary>
    public static AiProvider ProviderFor(AiRateLimitGroup group) => group switch
    {
        AiRateLimitGroup.Assistant => AiProvider.Anthropic,
        AiRateLimitGroup.DealQa => AiProvider.Anthropic,
        _ => throw new ArgumentOutOfRangeException(nameof(group), group, null),
    };

    /// <summary>
    /// 429 in the shared error envelope. The limit is a quota, like a rate limit with a long
    /// window, and Retry-After tells the client exactly when it resets. A ledger outage
    /// gets the rate limiter's code, since to the caller it is the same "wait and retry".
    /// </summary>
    private static Task RefuseAsync(HttpContext context, SpendCheck check)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter =
            Math.Max(1, (long)Math.Ceiling(check.RetryAfter.TotalSeconds)).ToString();
        context.Response.ContentType = "application/json; charset=utf-8";

        var (code, message) = check.LedgerUnavailable
            ? (ErrorCodes.RateLimited, "AI features are briefly unavailable. Wait a moment and ask again.")
            : (ErrorCodes.AiBudgetExhausted,
               "AI features have reached this month's spending limit and will be back next month.");

        return context.Response.WriteAsJsonAsync(
            new ErrorEnvelope(new ErrorBody(
                code, message, [], context.TraceIdentifier, DateTime.UtcNow.ToString("O"))),
            context.RequestAborted);
    }
}

/// <summary>
/// Settings that may be relaxed on a laptop but never in production.
///
/// <para>Both limits have an off switch, because eval runs need one. A switch that exists
/// will eventually be left in the wrong position, and "the rate limiter was off in prod"
/// is only ever discovered from the bill. So in Production the service refuses to start
/// instead: a boot failure is loud on the first deploy, a missing limit is silent.</para>
/// </summary>
public static class ProductionSafety
{
    public static void Validate(
        IHostEnvironment environment, RateLimitOptions rateLimit, SpendLimitOptions spendLimit)
    {
        if (!environment.IsProduction()) return;

        var off = new List<string>();
        if (!rateLimit.Enabled) off.Add("RateLimit:Enabled");
        if (!spendLimit.Enabled) off.Add("SpendLimit:Enabled");

        if (off.Count > 0)
            throw new InvalidOperationException(
                "Refusing to start in Production with AI spend protection off: "
                + string.Join(", ", off)
                + ". Set ASPNETCORE_ENVIRONMENT=Development to run without them locally.");
    }
}

public static class SpendLimiting
{
    public static IApplicationBuilder UseAiSpendLimit(this IApplicationBuilder app) =>
        app.UseMiddleware<SpendLimitMiddleware>();
}
