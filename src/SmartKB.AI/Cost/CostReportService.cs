using Microsoft.Extensions.DependencyInjection;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.AI.Cost;

/// <summary>成本汇总 DTO（均为应用层聚合，不依赖 EF）</summary>
public sealed record CostBucket(string Key, int Calls, long? Tokens, decimal? CostCny);

public sealed record CostSummaryDto(
    int Calls,
    long? TotalTokens,
    decimal? TotalCostCny,
    int PricedCalls,
    int UnpricedCalls,
    List<CostBucket> ByCategory,
    List<CostBucket> ByModel,
    List<CostBucket> ByKnowledgeBase,
    List<CostBucket> ByDay);

/// <summary>成本账本统计：按类别 / 模型 / 知识库范围 / 天拆解「钱花在哪」</summary>
public sealed class CostReportService(IServiceScopeFactory scopeFactory)
{
    public async Task<CostSummaryDto> GetSummaryAsync(int days, CancellationToken ct = default)
    {
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 365));
        List<AiCostEntry> rows;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICostStore>();
            rows = await store.ListSinceAsync(since, ct);
        }
        return Aggregate(rows);
    }

    /// <summary>纯函数聚合：InMemory / PG 同一份口径，便于单测</summary>
    public static CostSummaryDto Aggregate(IReadOnlyList<AiCostEntry> rows)
    {
        var tokens = rows.Sum(r => (long)(r.TotalTokens ?? 0));
        var priced = rows.Count(r => r.CostCny is not null);
        var total = rows.Sum(r => r.CostCny ?? 0m);

        return new CostSummaryDto(
            rows.Count,
            tokens > 0 ? tokens : null,
            priced > 0 ? Math.Round(total, 2) : null,
            priced,
            rows.Count - priced,
            Group(rows, r => r.Category),
            Group(rows, r => r.Model),
            Group(rows, r => r.KnowledgeBaseScope ?? "unknown"),
            Group(rows, r => r.CreatedAt.ToString("yyyy-MM-dd")));
    }

    private static List<CostBucket> Group(IReadOnlyList<AiCostEntry> rows, Func<AiCostEntry, string> key)
    {
        return rows.GroupBy(key)
            .Select(g =>
            {
                var t = g.Sum(r => (long)(r.TotalTokens ?? 0));
                var priced = g.Count(r => r.CostCny is not null);
                var cost = g.Sum(r => r.CostCny ?? 0m);
                return new CostBucket(g.Key, g.Count(), t > 0 ? t : null, priced > 0 ? Math.Round(cost, 4) : null);
            })
            .OrderByDescending(b => b.CostCny ?? 0m)
            .ThenByDescending(b => b.Calls)
            .ToList();
    }
}
