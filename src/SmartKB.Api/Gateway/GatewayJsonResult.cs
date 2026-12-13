using System.Text;

namespace SmartKB.Api.Gateway;

/// <summary>
/// 网关专用 JSON 结果：等价于迁移前控制器里手工构造的 <c>ContentResult</c>。
///
/// 为什么不用 <c>Results.Json</c>：网关必须复用同一个 <see cref="System.Text.Json.JsonSerializerOptions"/>
/// （<c>UnsafeRelaxedJsonEscaping</c>，否则中文会被转义成 \uXXXX，破坏 OpenAI 兼容输出），
/// 且响应头要精确保持 <c>application/json; charset=utf-8</c>。自定义 IResult 让序列化时机、
/// 状态码、Content-Type 与迁移前逐字节一致，同时保留 <see cref="StatusCode"/>/<see cref="Content"/>
/// 供单元测试断言。
/// </summary>
public sealed class GatewayJsonResult(int statusCode, string content) : IResult
{
    public int StatusCode { get; } = statusCode;

    public string Content { get; } = content;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCode;
        httpContext.Response.ContentType = "application/json; charset=utf-8";
        return httpContext.Response.WriteAsync(Content, Encoding.UTF8, httpContext.RequestAborted);
    }
}
