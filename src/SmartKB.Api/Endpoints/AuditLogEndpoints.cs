using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using SmartKB.Api.Problems;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 操作审计日志查询（仅管理员）。
/// 与迁移前的 <c>AuditLogsController</c> 一一对应：
///   GET /api/audit-logs            分页查询（分类/用户/成败/关键字/时间范围）
///   GET /api/audit-logs/approvals  工具审批决定查询
/// 状态码与响应体结构保持不变：非管理员 → 403（无 body），成功 → 200 + 分页 DTO。
/// </summary>
public static class AuditLogEndpoints
{
    public static IEndpointRouteBuilder MapAuditLogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/audit-logs").RequireAuthorization();

        group.MapGet("", GetList);
        group.MapGet("/approvals", GetApprovals);

        return app;
    }

    private static async Task<IResult> GetList(
        ClaimsPrincipal user,
        IAuditService audit,
        int page = 1,
        int pageSize = 20,
        string? category = null,
        long? userId = null,
        bool? success = null,
        string? keyword = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return ProblemResponse.Forbidden();

        var result = await audit.QueryAsync(
            new AuditLogQuery(page, pageSize, category, userId, success, keyword, from, to), ct);
        return Results.Ok(result);
    }

    /// <summary>
    /// 工具审批决定查询：批准 / 拒绝 / 超时 / 断开 / 撤销都在这里。
    /// 走 SignalR 的审批不经过操作审计过滤器，单独留痕。
    /// </summary>
    private static async Task<IResult> GetApprovals(
        ClaimsPrincipal user,
        IAuditService audit,
        int page = 1,
        int pageSize = 20,
        string? decision = null,
        long? sessionId = null,
        string? userId = null,
        string? keyword = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return ProblemResponse.Forbidden();

        var result = await audit.QueryApprovalsAsync(
            new ApprovalLogQuery(page, pageSize, decision, sessionId, userId, keyword, from, to), ct);
        return Results.Ok(result);
    }
}
