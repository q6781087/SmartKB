using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Services;

/// <summary>操作审计日志：写入与管理员查询</summary>
public interface IAuditService
{
    /// <summary>写一条审计。审计失败绝不抛给业务调用方（不能因日志拖垮请求）</summary>
    Task RecordAsync(SysAuditLog log, CancellationToken ct = default);

    Task<AuditLogPageDto> QueryAsync(AuditLogQuery query, CancellationToken ct = default);

    /// <summary>记一条工具审批决定（同样不允许把异常抛回审批流程）</summary>
    Task RecordApprovalAsync(ToolApprovalLog log, CancellationToken ct = default);

    /// <summary>审批决定查询（管理员）</summary>
    Task<ApprovalLogPageDto> QueryApprovalsAsync(
        ApprovalLogQuery query, CancellationToken ct = default);
}

public class AuditService(IAuditStore store, ILogger<AuditService> logger) : IAuditService
{
    public async Task RecordAsync(SysAuditLog log, CancellationToken ct = default)
    {
        try
        {
            store.AddAuditLog(log);
            await store.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // 审计写入失败只记日志，不影响业务请求结果
            logger.LogError(ex, "审计日志写入失败（action={Action}, path={Path}）", log.Action, log.Path);
        }
    }

    public async Task<AuditLogPageDto> QueryAsync(AuditLogQuery q, CancellationToken ct = default)
    {
        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 100);

        var result = await store.QueryAsync(new AuditPageQuery(
            q.Category, q.UserId, q.Success, q.Keyword, q.From, q.To,
            (page - 1) * pageSize, pageSize), ct);

        var items = result.Items
            .Select(l => new AuditLogDto(
                l.Id, l.UserId, l.UserName, l.Category, l.Action,
                l.Method, l.Path, l.StatusCode, l.DurationMs,
                l.IpAddress, l.UserAgent, l.ErrorMessage,
                l.Success, l.CreatedAt))
            .ToList();

        return new AuditLogPageDto(
            items, result.Total, page, pageSize, result.TodayCount, result.TodayFailures);
    }

    public async Task RecordApprovalAsync(ToolApprovalLog log, CancellationToken ct = default)
    {
        try
        {
            store.AddApprovalLog(log);
            await store.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "审批审计写入失败（request={RequestId}, decision={Decision}）",
                log.RequestId, log.Decision);
        }
    }

    public async Task<ApprovalLogPageDto> QueryApprovalsAsync(
        ApprovalLogQuery q, CancellationToken ct = default)
    {
        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 100);

        var result = await store.QueryApprovalsAsync(new ApprovalPageQuery(
            q.Decision, q.SessionId, q.UserId, q.Keyword, q.From, q.To,
            (page - 1) * pageSize, pageSize), ct);

        var items = result.Items
            .Select(l => new ApprovalLogDto(
                l.Id, l.RequestId, l.SessionId, l.UserId, l.UserName,
                l.ToolName, l.Summary, l.Decision, l.CreatedAt))
            .ToList();

        return new ApprovalLogPageDto(
            items, result.Total, page, pageSize, result.TodayCount, result.TodayDenied);
    }
}
