using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>操作审计与工具审批审计的 EF Core 实现</summary>
public sealed class AuditStore(SmartKbDbContext db) : StoreBase(db), IAuditStore
{
    public void AddAuditLog(SysAuditLog log) => Db.AuditLogs.Add(log);

    public void AddApprovalLog(ToolApprovalLog log) => Db.ApprovalLogs.Add(log);

    public async Task<AuditLogPageResult> QueryAsync(
        AuditPageQuery f, CancellationToken ct = default)
    {
        var query = Db.AuditLogs.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(f.Category))
            query = query.Where(l => l.Category == f.Category.Trim());
        if (f.UserId is { } userId)
            query = query.Where(l => l.UserId == userId);
        if (f.Success is { } success)
            query = query.Where(l => l.Success == success);
        if (f.From is { } from)
            query = query.Where(l => l.CreatedAt >= from);
        if (f.To is { } to)
            query = query.Where(l => l.CreatedAt <= to);
        if (!string.IsNullOrWhiteSpace(f.Keyword))
        {
            var kw = f.Keyword.Trim();
            query = query.Where(l =>
                (l.UserName != null && l.UserName.Contains(kw))
                || l.Path.Contains(kw)
                || l.Action.Contains(kw));
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(l => l.Id)
            .Skip(f.Skip)
            .Take(f.Take)
            .ToListAsync(ct);

        var today = DateTime.UtcNow.Date;
        var todayCount = await Db.AuditLogs.AsNoTracking()
            .CountAsync(l => l.CreatedAt >= today, ct);
        var todayFailures = await Db.AuditLogs.AsNoTracking()
            .CountAsync(l => l.CreatedAt >= today && !l.Success, ct);

        return new AuditLogPageResult(items, total, todayCount, todayFailures);
    }

    public async Task<ApprovalLogPageResult> QueryApprovalsAsync(
        ApprovalPageQuery f, CancellationToken ct = default)
    {
        var query = Db.ApprovalLogs.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(f.Decision))
            query = query.Where(l => l.Decision == f.Decision.Trim());
        if (f.SessionId is { } sid)
            query = query.Where(l => l.SessionId == sid);
        if (!string.IsNullOrWhiteSpace(f.UserId))
            query = query.Where(l => l.UserId == f.UserId.Trim());
        if (f.From is { } from)
            query = query.Where(l => l.CreatedAt >= from);
        if (f.To is { } to)
            query = query.Where(l => l.CreatedAt <= to);
        if (!string.IsNullOrWhiteSpace(f.Keyword))
        {
            var kw = f.Keyword.Trim();
            query = query.Where(l =>
                (l.UserName != null && l.UserName.Contains(kw))
                || l.ToolName.Contains(kw)
                || l.Summary.Contains(kw));
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(l => l.Id)
            .Skip(f.Skip)
            .Take(f.Take)
            .ToListAsync(ct);

        var today = DateTime.UtcNow.Date;
        var todayCount = await Db.ApprovalLogs.AsNoTracking()
            .CountAsync(l => l.CreatedAt >= today, ct);
        var todayDenied = await Db.ApprovalLogs.AsNoTracking()
            .CountAsync(l => l.CreatedAt >= today && l.Decision != "approved", ct);

        return new ApprovalLogPageResult(items, total, todayCount, todayDenied);
    }
}

/// <summary>AI 调用观测的 EF Core 实现</summary>
public sealed class AiUsageStore(SmartKbDbContext db) : StoreBase(db), IAiUsageStore
{
    public void Add(AiInvocationLog log) => Db.AiInvocationLogs.Add(log);

    public async Task<AiUsageAggregate> GetSummaryAsync(
        DateTime since, CancellationToken ct = default)
    {
        var logs = Db.AiInvocationLogs.AsNoTracking().Where(l => l.CreatedAt >= since);

        var total = await logs.CountAsync(ct);
        var success = await logs.CountAsync(l => l.Success, ct);
        var users = await logs.Select(l => l.UserId).Distinct().CountAsync(ct);

        // 聚合交给 SQL，避免拉明细
        var agg = await logs.GroupBy(_ => 1).Select(g => new
        {
            TotalTokens = (long?)g.Sum(x => x.TotalTokens ?? 0),
            InputTokens = (long?)g.Sum(x => x.InputTokens ?? 0),
            OutputTokens = (long?)g.Sum(x => x.OutputTokens ?? 0),
            AvgTtft = g.Where(x => x.FirstTokenMs != null).Average(x => (double?)x.FirstTokenMs),
            AvgTotal = g.Average(x => (double?)x.TotalMs)
        }).FirstOrDefaultAsync(ct);

        return new AiUsageAggregate(
            total, success, users,
            agg?.TotalTokens, agg?.InputTokens, agg?.OutputTokens,
            agg?.AvgTtft, agg?.AvgTotal);
    }

    public async Task<List<AiUsagePoint>> ListPointsAsync(
        DateTime since, CancellationToken ct = default) =>
        await Db.AiInvocationLogs.AsNoTracking()
            .Where(l => l.CreatedAt >= since)
            .Select(l => new AiUsagePoint(l.CreatedAt, l.Success, l.TotalTokens, l.TotalMs))
            .ToListAsync(ct);

    public Task<List<AiInvocationLog>> ListRecentAsync(
        int limit, CancellationToken ct = default) =>
        Db.AiInvocationLogs.AsNoTracking()
            .Include(l => l.User)
            .OrderByDescending(l => l.Id)
            .Take(limit)
            .ToListAsync(ct);
}
