using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace SmartKB.Api.Problems;

/// <summary>
/// 统一错误响应出口：RFC 9110 / RFC 7807 的 ProblemDetails。
///
/// 为什么要有这一层：
/// - Minimal API 的参数绑定失败默认是 **400 空体且不抛异常**（<c>RouteHandlerOptions.ThrowOnBadRequest</c>
///   为 false 时框架直接短路），外部拿不到任何诊断信息；开启该选项后统一从这里输出。
/// - 端点内主动拒绝（非管理员）与异常路径（业务规则 / 越权 / 未处理）必须共用同一个出口，
///   否则同一个 API 会出现多种错误信封。
///
/// 与前端契约的关键点：<see cref="ProblemDetails.Extensions"/> 带 <c>[JsonExtensionData]</c>，
/// 会被**平铺到 JSON 顶层**。因此在标准字段之外额外写入 <c>message</c>，
/// 让 <c>web/src/api/index.js</c> 里那句 <c>data?.message</c> 一行都不用改。
/// </summary>
public static class ProblemResponse
{
    /// <summary>端点内"仅管理员可用"的统一文案（原 403 为空体，前端只能显示 axios 的英文兜底）</summary>
    public const string ForbiddenMessage = "仅管理员可执行此操作";

    /// <summary>403：端点内主动拒绝（原 <c>Results.Forbid()</c> 的空体替换为此）</summary>
    public static IResult Forbidden(string message = ForbiddenMessage) =>
        new ProblemResult(StatusCodes.Status403Forbidden, "Forbidden", message, message);

    /// <summary>通用构造：中间件无法返回 <see cref="IResult"/>，因此另有 <see cref="WriteAsync"/></summary>
    public static IResult Create(int statusCode, string title, string? detail, string message) =>
        new ProblemResult(statusCode, title, detail, message);

    /// <summary>
    /// 直接把错误写进响应流（异常中间件用）。
    /// 交给 <see cref="IProblemDetailsService"/> 而不是自行序列化，是为了拿到框架自动补充的
    /// <c>type</c>（RFC 9110 章节链接）与 <c>traceId</c> 扩展字段。
    /// </summary>
    public static ValueTask WriteAsync(
        HttpContext http, int statusCode, string title, string? detail, string message,
        IReadOnlyDictionary<string, string[]>? errors = null)
    {
        http.Response.StatusCode = statusCode;

        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail,
            Instance = http.Request.Path
        };
        problem.Extensions["message"] = message;
        if (errors is not null) problem.Extensions["errors"] = errors;

        var service = http.RequestServices.GetRequiredService<IProblemDetailsService>();
        return service.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = problem
        });
    }

    private sealed class ProblemResult(int statusCode, string title, string? detail, string message) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) =>
            WriteAsync(httpContext, statusCode, title, detail, message).AsTask();
    }
}
