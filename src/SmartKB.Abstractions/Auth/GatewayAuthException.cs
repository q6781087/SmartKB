namespace SmartKB.Abstractions.Auth;

/// <summary>
/// 网关鉴权配置错误（区别于凭据无效）。
///
/// 凭据无效是调用方问题 → 401；本异常表示服务端自己没配好
/// （例如静态 Key 绑定的账号不存在或已禁用）→ 由接入层映射为 503，
/// 提示运维修配置而不是让调用方重试。
/// </summary>
public sealed class GatewayAuthException(string message) : Exception(message);
