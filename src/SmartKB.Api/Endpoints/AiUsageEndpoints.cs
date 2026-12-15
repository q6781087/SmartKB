using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using SmartKB.Api.Audit;
using SmartKB.Api.Problems;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// AI 调用观测统计（仅管理员）：每次问答的 token 用量、响应耗时、工具调用等。
/// 对应迁移前的 <c>AiUsageController</c>：
///   GET /api/ai-usage/summary
///   GET /api/ai-usage/daily
///   GET /api/ai-usage/recent
/// 只读端点，审计过滤器会自动跳过（GET 不计入审计）。
/// <c>days</c> 的 1–365 钳制、<c>limit</c> 不钳制，均与原实现保持一致。
/// </summary>
public static class AiUsageEndpoints
{
    public static IEndpointRouteBuilder MapAiUsageEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/ai-usage")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("/summary", Summary);
        group.MapGet("/daily", Daily);
        group.MapGet("/recent", Recent);

        return app;
    }

    /// <summary>汇总（近 N 天）：调用次数、成功率、token 总量、平均首字/总耗时、活跃用户数</summary>
    private static async Task<IResult> Summary(
        ClaimsPrincipal user, IAiUsageService usage, int days = 30)
        => !user.IsAdmin()
            ? ProblemResponse.Forbidden()
            : Results.Ok(await usage.GetSummaryAsync(Math.Clamp(days, 1, 365)));

    /// <summary>按天聚合（近 N 天，升序），供前端趋势图</summary>
    private static async Task<IResult> Daily(
        ClaimsPrincipal user, IAiUsageService usage, int days = 30)
        => !user.IsAdmin()
            ? ProblemResponse.Forbidden()
            : Results.Ok(await usage.GetDailyAsync(Math.Clamp(days, 1, 365)));

    /// <summary>最近调用明细（新→旧，默认 50 条）</summary>
    private static async Task<IResult> Recent(
        ClaimsPrincipal user, IAiUsageService usage, int limit = 50)
        => !user.IsAdmin()
            ? ProblemResponse.Forbidden()
            : Results.Ok(await usage.GetRecentAsync(limit));
}
