using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartKB.Abstractions.Configuration;

/// <summary>
/// MCP 双向配置：Server（把 SmartKB 能力暴露给外部 Agent）与 Client（接入外部 MCP Server 的工具）。
///
/// 安全约定：
/// - Server 侧 /mcp 默认关闭，鉴权完全复用 Gateway 那套（静态服务间 Key 或现有 JWT），
///   不另开一套凭据；知识库与工具权限按身份计算，请求无权扩大范围。
/// - Client 侧的外部 Server 地址与鉴权头只从配置/环境变量注入，密钥只从环境变量读取
///   （见 <see cref="McpClientServerConfig.AuthEnvVar"/>），绝不写进数据库或日志。
/// </summary>
public sealed class McpOptions
{
    public const string SectionName = "Mcp";

    /// <summary>是否启用 /mcp 端点（默认关）</summary>
    public bool ServerEnabled { get; set; }

    /// <summary>外部 MCP Server 列表（JSON 数组字符串，仅从配置/环境变量读，不进配置中心）</summary>
    public string ClientServersJson { get; set; } = "[]";

    /// <summary>拉取单个外部 Server 工具清单的超时秒数</summary>
    public int ListToolsTimeoutSeconds { get; set; } = 6;

    /// <summary>外部 Server 工具清单缓存秒数（避免每轮问答都拉取）</summary>
    public int ToolsCacheSeconds { get; set; } = 300;
}

/// <summary>一个外部 MCP Server 的接入声明</summary>
public sealed record McpClientServerConfig(
    string Name,
    string Url,
    string? AuthHeaderName = null,
    string? AuthEnvVar = null,
    string? AuthValuePrefix = null,
    bool Enabled = true)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// 解析配置列表；无效项（空地址、非 http/https、缺鉴权头配套）直接丢弃，
    /// 而不是让一条写错的配置拖垮整个外部工具接入。
    /// </summary>
    public static List<McpClientServerConfig> ParseAll(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var list = JsonSerializer.Deserialize<List<McpClientServerConfig>>(json, JsonOpts) ?? [];
            return list.Where(IsValid).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool IsValid(McpClientServerConfig c) =>
        !string.IsNullOrWhiteSpace(c.Name) &&
        Uri.TryCreate(c.Url, UriKind.Absolute, out var u) &&
        u.Scheme is "http" or "https";
}
