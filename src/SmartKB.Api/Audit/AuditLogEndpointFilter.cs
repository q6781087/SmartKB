using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using SmartKB.Application.Dtos;

namespace SmartKB.Api.Audit;

/// <summary>
/// 端点审计过滤器（全局唯一实现，MVC 管道移除后由它覆盖全部 /api 写操作）。
///
/// 行为要点：
/// 同样是"先放行、后记录"，且不吞异常——业务异常会穿透到 Program.cs 的中间件再被转成
/// 400/403/500，因此异常请求不会留下审计记录（与迁移前完全一致）。
///
/// 覆盖范围同样只有 /api 下的写操作；/v1 网关端点本来就不在审计范围内。
/// </summary>
public sealed class AuditLogEndpointFilter(IAuditLogWriter writer) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!AuditLogEntryFactory.ShouldRecord(http.Request))
            return await next(context);

        var stopwatch = Stopwatch.StartNew();
        var result = await next(context);
        stopwatch.Stop();

        // 登录请求此时尚未认证，用户名只能从已绑定的参数里取
        var loginUsername = context.Arguments.OfType<LoginRequest>().FirstOrDefault()?.Username;

        var entry = AuditLogEntryFactory.Create(
            http, loginUsername, result, exception: null, stopwatch.Elapsed);

        await writer.WriteAsync(entry);
        return result;
    }
}
