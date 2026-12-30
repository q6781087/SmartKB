namespace SmartKB.Abstractions.Configuration;

/// <summary>
/// A2A Server 配置（默认关闭，不留可达面）。
/// SmartKB 作为 A2A Agent 对外声明能力：公开卡片只声明协议级技能，
/// 知识库范围由调用者身份在认证后动态裁剪，绝不写进静态公开卡片。
/// </summary>
public sealed class A2aOptions
{
    public const string SectionName = "A2a";

    /// <summary>是否启用 /.well-known/agent-card.json 与 /a2a（默认关）</summary>
    public bool ServerEnabled { get; set; }

    /// <summary>对外可访问的基础地址，用于生成 Agent Card 的 supportedInterfaces.url；留空则用请求 Host</summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>Agent 名称（公开卡片）</summary>
    public string AgentName { get; set; } = "SmartKB 企业知识库智能体";

    /// <summary>Agent 描述（公开卡片，不含任何内部知识库清单）</summary>
    public string AgentDescription { get; set; } =
        "基于企业知识库的检索问答智能体；可见知识库范围按调用者身份经认证后动态确定。";
}
