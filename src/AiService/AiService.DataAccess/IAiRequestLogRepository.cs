using AiService.Models;
using Microsoft.EntityFrameworkCore;

namespace AiService.DataAccess;

public interface IAiRequestLogRepository
{
    Task AddAsync(AiRequestLog entry, CancellationToken ct = default);

    /// <summary>
    /// Total cost_usd per model for every row written at or after <paramref name="since"/>.
    /// Backs the monthly spend limit, which sums it by provider.
    /// </summary>
    Task<IReadOnlyDictionary<string, double>> GetCostByModelSinceAsync(
        DateTime since, CancellationToken ct = default);
}

public class AiRequestLogRepository(AiDbContext db) : IAiRequestLogRepository
{
    public async Task AddAsync(AiRequestLog entry, CancellationToken ct = default)
    {
        entry.Id = Guid.NewGuid().ToString();
        db.AiRequestLogs.Add(entry);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, double>> GetCostByModelSinceAsync(
        DateTime since, CancellationToken ct = default)
    {
        // created_at is text holding round-trip ("O") UTC timestamps, which sort the same
        // as the instants they encode, so a string comparison is a time comparison. A month
        // of rows at this volume is small; the caller caches the result for seconds.
        var sinceText = since.ToUniversalTime().ToString("O");

        var rows = await db.AiRequestLogs
            .AsNoTracking()
            .Where(l => string.Compare(l.CreatedAt, sinceText) >= 0)
            .GroupBy(l => l.Model)
            .Select(g => new { Model = g.Key, Cost = g.Sum(l => l.CostUsd ?? 0) })
            .ToListAsync(ct);

        return rows.ToDictionary(r => r.Model, r => r.Cost);
    }
}
