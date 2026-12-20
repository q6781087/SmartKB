using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SmartKB.Api.Health;
using SmartKB.Api.Problems;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 健康探测的两种可见面，同一个探测结果：
/// <list type="bullet">
/// <item>匿名 <c>GET /health</c>：探活自动化消费，只看状态码与分项状态。
/// 响应不含 Detail——存储路径、LLM 端点与模式、数据库错误消息对排障有用，
/// 对公网侦察者同样有用（Nginx 会把 /health 反代出去）。</item>
/// <item>管理员 <c>GET /api/health/report</c>：完整报告含 Detail，运维排障用。</item>
/// </list>
/// </summary>
public static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        // 分级响应：unhealthy（DB、存储故障）→ 503；degraded（LLM 抖动、索引缺失）→ 200，
        // 避免编排器误重启容器。缓存 10 秒（HealthCheckCache），探活高峰不重复打穿到 LLM /models。
        app.MapGet("/health", async (IHealthProbe probe, HttpContext ctx) =>
        {
            var report = await probe.CheckAsync(ctx.RequestAborted);
            return Results.Json(report.ToSummary(), statusCode: report.Status == "unhealthy"
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status200OK);
        }).AllowAnonymous();

        app.MapGet("/api/health/report", async (ClaimsPrincipal user, IHealthProbe probe, CancellationToken ct) =>
        {
            if (!user.IsAdmin()) return ProblemResponse.Forbidden();
            return Results.Ok(await probe.CheckAsync(ct));
        }).RequireAuthorization();

        return app;
    }
}
