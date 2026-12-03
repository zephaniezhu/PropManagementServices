using AiService.DataAccess;
using AiService.Models;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace AiService.Tests;

/// <summary>
/// A throwaway Postgres with ai-service's migrations applied. Skips when Docker is missing,
/// and fails red when CI requires containers — the same policy as <see cref="RedisFixture"/>.
/// </summary>
public class AiDbFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string? ConnectionString { get; private set; }
    public string? Unavailable { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new PostgreSqlBuilder().WithImage("postgres:16-alpine").Build();
            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();

            await using var db = CreateContext(ConnectionString);
            await db.Database.MigrateAsync();
        }
        catch (Exception ex) when (!ContainerPolicy.Required)
        {
            Unavailable = $"Postgres container unavailable ({ex.GetType().Name}: {ex.Message}). Is Docker running?";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }

    public AiDbContext Require()
    {
        Assert.SkipWhen(ConnectionString is null, Unavailable ?? "Postgres unavailable.");
        return CreateContext(ConnectionString!);
    }

    private static AiDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<AiDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options);
}

/// <summary>
/// The query behind the monthly limit, against real Postgres. The fake ledger in the unit
/// tests takes the month boundary on trust; this checks that a text created_at compares
/// the way time does, and that costs are summed per model.
/// </summary>
[Trait("Category", "Integration")]
public class AiRequestLogSpendQueryTests(AiDbFixture fixture) : IClassFixture<AiDbFixture>
{
    private static AiRequestLog Row(string model, double? cost, DateTime at) => new()
    {
        Id = "",
        Feature = "deal_qa",
        Model = model,
        InputTokens = 100,
        OutputTokens = 10,
        LatencyMs = 1,
        CostUsd = cost,
        Succeeded = true,
        // Written exactly as RequestLedger writes it.
        CreatedAt = at.ToString("O"),
    };

    [Fact]
    public async Task Sums_cost_per_model_from_the_start_of_the_month()
    {
        await using var db = fixture.Require();
        var repo = new AiRequestLogRepository(db);
        var monthStart = new DateTime(2031, 3, 1, 0, 0, 0, DateTimeKind.Utc);

        // Last instant of the previous month: excluded.
        await repo.AddAsync(Row("claude-sonnet-5", 5.00, monthStart.AddTicks(-1)));
        // First instant of the month and later: included.
        await repo.AddAsync(Row("claude-sonnet-5", 0.10, monthStart));
        await repo.AddAsync(Row("claude-sonnet-5", 0.25, monthStart.AddDays(14)));
        await repo.AddAsync(Row("rationale-default", 0.02, monthStart.AddDays(3)));
        // A skipped call with no cost recorded counts as zero, not as a null that voids the sum.
        await repo.AddAsync(Row("claude-sonnet-5", null, monthStart.AddDays(2)));

        var byModel = await repo.GetCostByModelSinceAsync(monthStart);

        Assert.Equal(2, byModel.Count);
        Assert.Equal(0.35, byModel["claude-sonnet-5"], precision: 9);
        Assert.Equal(0.02, byModel["rationale-default"], precision: 9);
    }

    [Fact]
    public async Task An_empty_month_is_an_empty_result()
    {
        await using var db = fixture.Require();
        var repo = new AiRequestLogRepository(db);

        var byModel = await repo.GetCostByModelSinceAsync(new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Empty(byModel);
    }
}
