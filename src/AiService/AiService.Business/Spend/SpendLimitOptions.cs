namespace AiService.Business.Spend;

/// <summary>The two companies this service pays for model calls.</summary>
public enum AiProvider
{
    /// <summary>Deal Q&amp;A and the assistant, called directly through the Anthropic SDK.</summary>
    Anthropic,

    /// <summary>The deal-score rationale worker, called through the LiteLLM proxy.</summary>
    OpenAi,
}

/// <summary>
/// Monthly spend ceilings per provider, from the "SpendLimit" config section.
///
/// <para><b>Why in the service, when the providers have their own limits.</b> They do, and
/// they should be set too (see the README): they are the backstop that also covers callers
/// this service never sees, such as the eval judge run from scripts/. But a provider limit
/// fails as an opaque upstream error in the middle of a streamed answer, is set by hand in
/// two consoles, and cannot be tested. This one refuses before any work starts, with a
/// Retry-After that says when the month turns over, and its behaviour is covered by tests.
/// Set it below the provider limit so this one is the one that trips.</para>
///
/// <para><b>Rate limits are not a substitute.</b> RateLimitOptions holds one user near
/// $6/hour at worst; it does not bound the number of users, or a month of hours. A spend
/// limit is the only thing here that bounds the bill.</para>
///
/// <para><b>Counted from ai_request_log.</b> Every model call this service makes already
/// writes a priced row there, so the limit and the ledger cannot disagree about what was
/// spent. The month is the calendar month in UTC, matching how both providers bill.</para>
/// </summary>
public class SpendLimitOptions
{
    /// <summary>
    /// Off switch for local work. ai-service refuses to start in Production with this off;
    /// see <c>ProductionSafety</c> in the Api.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// USD per calendar month on Claude. About 230 worst-case assistant questions or ~1,400
    /// Deal Q&amp;A answers at the measured prices — ample for a handful of testers, and small
    /// enough that a runaway loop is an annoyance rather than a bill.
    /// </summary>
    public double AnthropicMonthlyUsd { get; set; } = 20;

    /// <summary>
    /// USD per calendar month on OpenAI through LiteLLM. The rationale worker spends about a
    /// cent and a half for a full pass over every scored deal, so this is mostly headroom.
    /// </summary>
    public double OpenAiMonthlyUsd { get; set; } = 10;

    /// <summary>Fraction of a limit at which a warning is logged, once per provider per month.</summary>
    public double WarnFraction { get; set; } = 0.8;

    /// <summary>
    /// How long a month-to-date total is reused before the ledger is read again. This is
    /// also how far over the limit spend can run: requests admitted inside this window all
    /// see the same total. Thirty seconds of traffic at this scale is cents.
    /// </summary>
    public int CacheSeconds { get; set; } = 30;

    /// <summary>Retry-After to advertise when the ledger cannot be read.</summary>
    public int UnavailableRetryAfterSeconds { get; set; } = 30;

    public double LimitFor(AiProvider provider) =>
        provider == AiProvider.Anthropic ? AnthropicMonthlyUsd : OpenAiMonthlyUsd;
}
