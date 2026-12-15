namespace SmartKB.Api.Gateway;

/// <summary>
/// OpenAI 兼容网关的协议策略配置（只放"请求怎么收"的约束）。
///
/// 与鉴权凭据（<c>GatewayAuthOptions</c>）分开：这里随客户端兼容性变化，
/// 凭据随部署环境变化。两者从同一个 <c>Gateway</c> 配置节绑定，配置键名不变。
/// 网关总开关 <c>Gateway:Enabled</c> 归鉴权配置持有——网关就绪判定即"凭据齐备"，
/// 放两份会出现两个真相源。
/// </summary>
public sealed class GatewayProtocolOptions
{
    /// <summary>是否允许请求里的 system 消息覆盖系统提示词（默认关，统一由配置中心管控）</summary>
    public bool AllowSystemPrompt { get; set; }

    /// <summary>单次请求最多携带的消息条数</summary>
    public int MaxMessages { get; set; } = 32;

    /// <summary>单条问题最大字符数</summary>
    public int MaxQuestionChars { get; set; } = 8000;
}
