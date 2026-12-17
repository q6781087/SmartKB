using System.Text.Json;
using HandlerR.Abstractions;
using SmartKB.Application.Common;

namespace SmartKB.Api.Problems;

/// <summary>
/// 全局异常 → ProblemDetails 转换中间件。
///
/// 从 <c>Program.cs</c> 的内联 lambda 抽出来，仅为了两点：可单元测试（构造 <c>WebApplication</c>
/// 挂上它就能断言各类异常的输出）、以及让"错误信封"只有一个实现入口。
///
/// | 异常 | 状态码 | message（前端读的那个字段） | detail |
/// |---|---|---|---|
/// | <c>RequestValidationException</c> | 400 | 首条校验错误 | 同 message，另附字段错误 |
/// | <c>BadHttpRequestException</c>（参数/请求体解析失败） | 400 | 请求参数格式不正确 | 框架的英文技术描述 |
/// | <c>ForbiddenException</c> | 403 | 业务文案 | 同 message |
/// | <c>BusinessRuleException</c> | 400 | 业务文案 | 同 message |
/// | 其余 | 500 | 服务器内部错误 | **留空**，防内部细节外泄 |
/// </summary>
public sealed class ExceptionProblemMiddleware(
    RequestDelegate next, ILogger<ExceptionProblemMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException ex)
        {
            // 仅在 RouteHandlerOptions.ThrowOnBadRequest = true 时才会走到这里
            await ProblemResponse.WriteAsync(context, StatusCodes.Status400BadRequest,
                "Bad Request", detail: ex.Message, message: "请求参数格式不正确");
        }
        catch (RequestValidationException ex)
        {
            var errors = ex.Errors.GroupBy(e => JsonNamingPolicy.CamelCase.ConvertName(e.Identifier))
                .ToDictionary(group => group.Key, group => group.Select(e => e.Message).ToArray());
            var message = ex.Errors.Count > 0 ? ex.Errors[0].Message : "请求参数校验失败";
            await ProblemResponse.WriteAsync(context, StatusCodes.Status400BadRequest,
                "Validation Failed", detail: message, message: message, errors: errors);
        }
        catch (ForbiddenException ex)
        {
            await ProblemResponse.WriteAsync(context, StatusCodes.Status403Forbidden,
                "Forbidden", detail: ex.Message, message: ex.Message);
        }
        catch (BusinessRuleException ex)
        {
            await ProblemResponse.WriteAsync(context, StatusCodes.Status400BadRequest,
                "Business Rule Violation", detail: ex.Message, message: ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "未处理异常 {TraceId}", context.TraceIdentifier);
            await ProblemResponse.WriteAsync(context, StatusCodes.Status500InternalServerError,
                "Internal Server Error", detail: null, message: "服务器内部错误");
        }
    }
}
