using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Api.Audit;

/// <summary>
/// 一条待落库的审计记录：纯数据，不含 HttpContext / MVC 类型。
///
/// 拆出来是为了让审计逻辑与"请求管道形态"解耦：
/// <see cref="AuditLogEndpointFilter"/> 只负责把请求上下文翻译成
/// 这个形状，落库与字段推导只有一份实现。以后若再接入新的管道形态，
/// 也只需加一个把上下文搬到 <see cref="AuditLogEntry"/> 的适配器。
/// </summary>
public sealed record AuditLogEntry(
    long? UserId,
    string? UserName,
    string Category,
    string Action,
    string Method,
    string Path,
    int StatusCode,
    int DurationMs,
    string? IpAddress,
    string? UserAgent,
    string? ErrorMessage)
{
    /// <summary>2xx / 3xx 视为成功；其余（含 499 客户端断开）记为失败</summary>
    public bool Success => StatusCode is >= 200 and < 400;

    public SysAuditLog ToEntity() => new()
    {
        UserId = UserId,
        UserName = UserName,
        Category = Category,
        Action = Action,
        Method = Method,
        Path = Path,
        StatusCode = StatusCode,
        DurationMs = DurationMs,
        IpAddress = IpAddress,
        UserAgent = UserAgent,
        ErrorMessage = ErrorMessage,
        Success = Success
    };
}
