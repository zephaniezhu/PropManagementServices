using AiService.DataAccess;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiService.Business.Spend;

/// <summary>The answer to "may this provider be called now?".</summary>
public sealed record SpendCheck(
    AiProvider Provider,
    bool Allowed,
    double SpentUsd,
    double LimitUsd,
    TimeSpan RetryAfter,
    bool LedgerUnavailable = false);

/// <summary>
/// Decides whether a provider still has budget left this month, from the month-to-date
/// total in ai_request_log.
///
/// <para><b>Checked before a request starts, not before every model call.</b> One
/// assistant question is up to six Claude turns; stopping it at turn four would throw away
/// the three already paid for and return nothing. Letting an admitted question finish
/// overshoots the limit by at most one question (~$0.10), which is the better trade.</para>
///
/// <para><b>Fails closed</b>, for the same reason the rate limiter does: if the ledger
/// cannot be read nothing here can tell whether the month is over budget, and guessing
/// "under" is the unbounded way of being wrong.</para>
///
/// <para>A singleton holding one cached snapshot, so a busy minute costs a couple of ledger
/// reads rather than one per request. The repository is scoped (it wraps a DbContext), so
/// it is resolved from a fresh scope per refresh.</para>
/// </summary>
public class SpendGuard(
    IServiceScopeFactory scopes,
    IOptions<SpendLimitOptions> options,
    ILogger<SpendGuard> logger,
    TimeProvider? timeProvider = null)
{
    private readonly SpendLimitOptions _options = options.Value;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly HashSet<(AiProvider, DateTime)> _warned = [];

    private Snapshot? _snapshot;

    private sealed record Snapshot(DateTime MonthStart, DateTimeOffset FetchedAt, double Anthropic, double OpenAi)
    {
        public double SpentOn(AiProvider provider) =>
            provider == AiProvider.Anthropic ? Anthropic : OpenAi;
    }

    /// <summary>
    /// Which provider a ledger row's model belongs to. Claude model ids all start with
    /// "claude"; every other model in the ledger is a LiteLLM route, and LiteLLM only fronts
    /// OpenAI for anything that costs money.
    /// </summary>
    public static AiProvider ProviderOf(string model) =>
        model.StartsWith("claude", StringComparison.OrdinalIgnoreCase) ? AiProvider.Anthropic : AiProvider.OpenAi;

    public async Task<SpendCheck> CheckAsync(AiProvider provider, CancellationToken ct = default)
    {
        var limit = _options.LimitFor(provider);
        if (!_options.Enabled)
            return new SpendCheck(provider, true, 0, limit, TimeSpan.Zero);

        var now = _time.GetUtcNow();
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        Snapshot snapshot;
        try
        {
            snapshot = await GetSnapshotAsync(now, monthStart, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Spend ledger unavailable; refusing {Provider} call.", provider);
            return new SpendCheck(provider, false, 0, limit,
                TimeSpan.FromSeconds(_options.UnavailableRetryAfterSeconds), LedgerUnavailable: true);
        }

        var spent = snapshot.SpentOn(provider);
        WarnOnce(provider, monthStart, spent, limit);

        if (spent < limit)
            return new SpendCheck(provider, true, spent, limit, TimeSpan.Zero);

        var nextMonth = monthStart.AddMonths(1);
        logger.LogWarning(
            "{Provider} monthly spend limit reached: ${Spent:F2} of ${Limit:F2}; refusing until {Reset:O}.",
            provider, spent, limit, nextMonth);
        return new SpendCheck(provider, false, spent, limit, nextMonth - now.UtcDateTime);
    }

    private async Task<Snapshot> GetSnapshotAsync(DateTimeOffset now, DateTime monthStart, CancellationToken ct)
    {
        if (IsFresh(_snapshot, now, monthStart)) return _snapshot!;

        await _refresh.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while this one waited.
            if (IsFresh(_snapshot, now, monthStart)) return _snapshot!;

            using var scope = scopes.CreateScope();
            var ledger = scope.ServiceProvider.GetRequiredService<IAiRequestLogRepository>();
            var byModel = await ledger.GetCostByModelSinceAsync(monthStart, ct);

            double anthropic = 0, openAi = 0;
            foreach (var (model, cost) in byModel)
            {
                if (ProviderOf(model) == AiProvider.Anthropic) anthropic += cost;
                else openAi += cost;
            }

            return _snapshot = new Snapshot(monthStart, now, anthropic, openAi);
        }
        finally
        {
            _refresh.Release();
        }
    }

    private bool IsFresh(Snapshot? s, DateTimeOffset now, DateTime monthStart) =>
        s is not null
        && s.MonthStart == monthStart
        && now - s.FetchedAt < TimeSpan.FromSeconds(_options.CacheSeconds);

    private void WarnOnce(AiProvider provider, DateTime monthStart, double spent, double limit)
    {
        if (spent < limit * _options.WarnFraction) return;
        lock (_warned)
        {
            if (!_warned.Add((provider, monthStart))) return;
        }
        logger.LogWarning(
            "{Provider} spend is at ${Spent:F2} of its ${Limit:F2} monthly limit.", provider, spent, limit);
    }
}
