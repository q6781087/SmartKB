using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Services;

/// <summary>AI 调用观测：落库 + 统计查询（token / 耗时 / 成功率）</summary>
public interface IAiUsageService
{
    Task LogAsync(AiInvocationLog log);

    /// <summary>汇总（近 days 天）</summary>
    Task<AiUsageSummaryDto> GetSummaryAsync(int days = 30);

    /// <summary>按天聚合（近 days 天，升序）</summary>
    Task<List<AiDailyUsageDto>> GetDailyAsync(int days = 30);

    /// <summary>最近调用明细（新→旧）</summary>
    Task<List<AiInvocationDto>> GetRecentAsync(int limit = 50);
}

public class AiUsageService(IAiUsageStore store) : IAiUsageService
{
    public async Task LogAsync(AiInvocationLog log)
    {
        store.Add(log);
        await store.SaveChangesAsync();
    }

    public async Task<AiUsageSummaryDto> GetSummaryAsync(int days = 30)
    {
        var since = DateTime.UtcNow.AddDays(-days);
        var agg = await store.GetSummaryAsync(since);

        return new AiUsageSummaryDto(
            agg.Total, agg.Success, agg.Total == 0 ? 1 : Math.Round(agg.Success * 100.0 / agg.Total, 1),
            agg.TotalTokens, agg.InputTokens, agg.OutputTokens,
            agg.AvgFirstTokenMs.HasValue ? Math.Round(agg.AvgFirstTokenMs.Value, 0) : null,
            agg.AvgTotalMs.HasValue ? Math.Round(agg.AvgTotalMs.Value, 0) : null,
            agg.DistinctUsers);
    }

    public async Task<List<AiDailyUsageDto>> GetDailyAsync(int days = 30)
    {
        var since = DateTime.UtcNow.AddDays(-days);

        // EF Core + Npgsql 无法把 GroupBy(new DateTime(年,月,日)) + 条件投影翻译成 SQL，
        // 在 PostgreSQL 上会抛 InvalidOperationException，导致 /api/ai-usage/daily 直接 500。
        // 改为只投影聚合所需的 4 列，在内存中按 UTC 日期分组：
        // 每行仅 4 个标量、天数受 days(≤365) 约束，关系型 / InMemory 行为一致且可单测。
        var rows = await store.ListPointsAsync(since);

        return rows
            .GroupBy(l => l.CreatedAt.Date)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var tokens = g.Sum(x => (long)(x.TotalTokens ?? 0));
                return new AiDailyUsageDto(
                    g.Key,
                    g.Count(),
                    g.Count(x => !x.Success),
                    tokens > 0 ? tokens : null,
                    g.Average(x => (double)x.TotalMs));
            })
            .ToList();
    }

    public async Task<List<AiInvocationDto>> GetRecentAsync(int limit = 50) =>
        (await store.ListRecentAsync(Math.Clamp(limit, 1, 200)))
        .Select(l => new AiInvocationDto(
            l.Id, l.SessionId,
            l.User != null ? l.User.DisplayName : $"用户{ l.UserId }",
            l.Model, l.Question,
            l.InputTokens, l.OutputTokens, l.TotalTokens,
            l.FirstTokenMs, l.TotalMs, l.ToolCalls, l.RetrievedChunks,
            l.Success, l.ErrorMessage, l.CreatedAt))
        .ToList();
}
