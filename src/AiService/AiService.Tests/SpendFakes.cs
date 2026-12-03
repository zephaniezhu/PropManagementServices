using AiService.Business.Spend;
using AiService.DataAccess;
using AiService.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiService.Tests;

/// <summary>
/// An ai_request_log that answers the month-to-date query from a dictionary, and counts how
/// often it was asked — the guard's cache is part of what is under test.
/// </summary>
public class FakeAiRequestLogRepository : IAiRequestLogRepository
{
    public Dictionary<string, double> CostByModel { get; set; } = [];
    public Exception? Failure { get; set; }
    public int Reads { get; private set; }
    public DateTime? LastSince { get; private set; }
    public List<AiRequestLog> Added { get; } = [];

    public Task AddAsync(AiRequestLog entry, CancellationToken ct = default)
    {
        Added.Add(entry);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, double>> GetCostByModelSinceAsync(
        DateTime since, CancellationToken ct = default)
    {
        Reads++;
        LastSince = since;
        if (Failure is not null) throw Failure;
        return Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>(CostByModel));
    }
}

/// <summary>A clock the test can move.</summary>
public sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public static class SpendGuards
{
    public static SpendLimitOptions Options(
        bool enabled = true, double anthropic = 20, double openAi = 10, int cacheSeconds = 30) => new()
    {
        Enabled = enabled,
        AnthropicMonthlyUsd = anthropic,
        OpenAiMonthlyUsd = openAi,
        CacheSeconds = cacheSeconds,
        UnavailableRetryAfterSeconds = 30,
    };

    /// <summary>A real <see cref="SpendGuard"/> over the fake ledger, resolved through a scope
    /// exactly as the guard does in the app.</summary>
    public static SpendGuard Create(
        FakeAiRequestLogRepository ledger, SpendLimitOptions options, TimeProvider time)
    {
        var services = new ServiceCollection();
        services.AddScoped<IAiRequestLogRepository>(_ => ledger);
        var provider = services.BuildServiceProvider();

        return new SpendGuard(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<SpendGuard>.Instance,
            time);
    }
}
