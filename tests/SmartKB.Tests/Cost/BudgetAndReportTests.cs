using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.AI.Cost;
using SmartKB.Infrastructure;
using SmartKB.Infrastructure.Persistence;
using SmartKB.Tests.Support;
using Xunit;

namespace SmartKB.Tests.Cost;

public class BudgetAndReportTests
{
    [Theory]
    [InlineData(0, 10, "global", true)]
    [InlineData(9.99, 10, "global", true)]
    [InlineData(10, 10, "global", false)]
    [InlineData(12, 10, "global", false)]
    [InlineData(10, 0, "global", true)]   // 上限<=0 视为不设限
    public void BudgetGuard_DecideRespectsThreshold(decimal spent, decimal limit, string scope, bool allowed)
    {
        var d = BudgetGuard.Decide(spent, limit, scope);
        Assert.Equal(allowed, d.Allowed);
        if (!allowed) Assert.Contains("预算已用尽", d.Reason);
    }

    [Fact]
    public void UtcDayStart_IsMidnightUtc()
    {
        var start = BudgetGuard.UtcDayStart(new DateTime(2026, 12, 27, 14, 30, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc), start);
    }

    [Fact]
    public async Task CostStore_SumCostFiltersByKnowledgeBaseScopeSnapshot()
    {
        await using var db = TestDb.Create();
        var store = new CostStore(db);
        db.AiCostEntries.AddRange(
            Entry(1.0m, "1,2", DateTime.UtcNow),
            Entry(2.0m, "2,3", DateTime.UtcNow),
            Entry(4.0m, "all", DateTime.UtcNow),
            Entry(8.0m, null, DateTime.UtcNow),
            Entry(100m, "1", DateTime.UtcNow.AddDays(-3)));  // 窗口外
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var since = DateTime.UtcNow.AddDays(-1);
        Assert.Equal(15.0m, await store.SumCostAsync(since, null, TestContext.Current.CancellationToken));
        // 库1 命中 "1,2" 与 "all"：1 + 4 = 5
        Assert.Equal(5.0m, await store.SumCostAsync(since, 1, TestContext.Current.CancellationToken));
        // 库3 命中 "2,3" 与 "all"：2 + 4 = 6
        Assert.Equal(6.0m, await store.SumCostAsync(since, 3, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void CostReport_AggregatesByCategoryModelKbAndDay()
    {
        var now = DateTime.UtcNow;
        var rows = new[]
        {
            Entry(0.005m, "1", now, "chat", "glm-4.7"),
            Entry(0.002m, "1", now, "rewrite", "glm-4.7"),
            Entry(null, "2", now, "eval_judge", "glm-4.7"),
            Entry(0.010m, "all", now.AddDays(-1), "chat", "qwen3")
        };
        var summary = CostReportService.Aggregate(rows);

        Assert.Equal(4, summary.Calls);
        Assert.Equal(3, summary.PricedCalls);
        Assert.Equal(1, summary.UnpricedCalls);
        Assert.Equal(0.02m, summary.TotalCostCny); // 汇总四舍五入到分
        var chat = Assert.Single(summary.ByCategory, c => c.Key == "chat");
        Assert.Equal(2, chat.Calls);
        Assert.Equal(0.015m, chat.CostCny);
        Assert.Equal(2, summary.ByDay.Count);
        Assert.Contains(summary.ByModel, m => m.Key == "glm-4.7" && m.Calls == 3);
    }

    [Fact]
    public async Task BudgetGuard_CheckUsesInjectedCostStore()
    {
        await using var db = TestDb.Create();
        db.AiCostEntries.AddRange(
            Entry(6.0m, "all", DateTime.UtcNow),
            Entry(5.0m, "all", DateTime.UtcNow));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var services = new ServiceCollection();
        services.AddSingleton<ICostStore>(new CostStore(db));
        services.AddSingleton(Options.Create(new CostOptions
        {
            BudgetEnabled = true, BudgetDailyCny = 10m, BudgetScope = "global"
        }));
        services.AddLogging();
        await using var sp = services.BuildServiceProvider();

        var guard = new BudgetGuard(sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IOptions<CostOptions>>(),
            NullLogger<BudgetGuard>.Instance);

        var decision = await guard.CheckAsync([1], TestContext.Current.CancellationToken);
        Assert.False(decision.Allowed);
        Assert.Contains("¥11.00", decision.Reason);
    }

    private static AiCostEntry Entry(decimal? cost, string? scope, DateTime at,
        string category = "chat", string model = "glm-4.7") => new()
    {
        Category = category,
        Model = model,
        KnowledgeBaseScope = scope,
        InputTokens = 1000,
        OutputTokens = 500,
        TotalTokens = 1500,
        CostCny = cost,
        CreatedAt = at
    };
}
