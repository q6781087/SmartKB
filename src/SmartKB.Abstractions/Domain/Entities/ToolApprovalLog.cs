namespace SmartKB.Abstractions.Domain.Entities;

/// <summary>
/// 工具调用审批审计：每一次审批请求结算时记一条。
///
/// 为什么单独一张表：操作审计表（SysAuditLog）由 HTTP ActionFilter 写入，
/// 而审批决定走 SignalR Hub 方法，不经过 MVC 过滤器，覆盖不到。
///
/// 安全边界：只记摘要（工具名 + 参数摘要，来自给用户看的确认弹窗），
/// 不记请求体、不记密钥、不记接口地址。
/// </summary>
public class ToolApprovalLog
{
    public long Id { get; set; }

    /// <summary>审批请求编号，与推给前端的 approval_request.id 对应</summary>
    public string RequestId { get; set; } = string.Empty;

    /// <summary>关联的问答会话（后台试运行等无会话场景为空）</summary>
    public long? SessionId { get; set; }

    /// <summary>审批人（发起问答的用户；网关场景下为网关用户标识）</summary>
    public string UserId { get; set; } = string.Empty;

    public string? UserName { get; set; }

    /// <summary>工具显示名</summary>
    public string ToolName { get; set; } = string.Empty;

    /// <summary>调用参数摘要（已截断，不含密钥）</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>结算结果：approved / rejected / timeout / disconnected / revoked</summary>
    public string Decision { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
