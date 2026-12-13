namespace SmartKB.Abstractions.Auth;

/// <summary>
/// 网关调用者身份。只含业务身份，不含任何凭据材料——
/// 落日志、进观测、返回错误响应时都不会泄漏 Key 或 Token。
/// </summary>
public sealed record GatewayIdentity(long UserId, string Username, bool IsAdmin);

/// <summary>
/// 已验签的调用者 claims。
///
/// 由接入层把 <c>ClaimsPrincipal</c> 翻译成这个中性结构后传入内层：
/// 内层不认 ASP.NET 类型，才能对"claims → 身份"这条映射做纯内存单测。
/// 验签本身仍留在接入层（ASP.NET 认证管道职责）。
/// </summary>
public sealed record GatewayClaims(long UserId, string? Username, bool IsAdmin);
