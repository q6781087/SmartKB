namespace SmartKB.Abstractions.Auth;

/// <summary>
/// 网关鉴权凭据配置（只放"能不能认人"所需的三项）。
///
/// 与协议策略（<c>GatewayProtocolOptions</c>：system 覆盖、消息条数、问题长度）
/// 分开是因为它们的变化原因不同：凭据随部署环境变，协议随客户端兼容性变。
/// 两者都从同一个 <c>Gateway</c> 配置节绑定，配置键名不变。
///
/// ApiKey 只从环境变量注入（Gateway__ApiKey），绝不出现在 appsettings.json、
/// 日志或响应里。
/// </summary>
public sealed class GatewayAuthOptions
{
    /// <summary>鉴权开关：关掉时静态 Key 路径不可用（网关整体开关在协议配置侧判定）</summary>
    public bool Enabled { get; set; }

    /// <summary>服务间调用的静态 Bearer Key（仅环境变量）</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>静态 Key 绑定到的真实账号（按该账号计算知识库与工具权限）</summary>
    public string ServiceUsername { get; set; } = string.Empty;

    /// <summary>静态 Key 路径是否具备全部必要条件</summary>
    public bool Configured => Enabled
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ServiceUsername);
}
