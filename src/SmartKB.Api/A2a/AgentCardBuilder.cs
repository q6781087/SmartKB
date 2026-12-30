using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Api.A2a;

/// <summary>
/// A2A Agent Card（v1.0）构造器。核心不变量：
/// - 公开卡片（/.well-known/agent-card.json，匿名可读）只声明协议级技能与鉴权方式，
///   绝不写入任何知识库 Id/Name——既防内部信息泄露，也避免"声明能力 ≠ 实际能力"；
/// - 扩展卡片（认证后 GetExtendedAgentCard 返回）才把该身份实际可见的知识库清单写进去。
/// 这正是 A2A v1.0 规范 capabilities.extendedAgentCard 机制的落点：
/// 静态声明与按身份动态裁剪的权限，分两张卡片表达，而不是往一张静态卡里硬塞。
/// </summary>
public static class AgentCardBuilder
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    public const string ProtocolVersion = "1.0";
    public const string AgentVersion = "1.0.0";
    public const string JsonRpcRoute = "/a2a";

    public const string SkillKnowledgeQa = "knowledge_qa";
    public const string SkillQueryLedger = "query_ledger";
    public const string SecuritySchemeName = "bearer";

    /// <summary>公开卡片：与身份无关，可被任何发现者匿名读取，不含任何知识库信息。</summary>
    public static string BuildPublicCard(A2aOptions options, string baseUrl)
    {
        var card = BaseCard(options, baseUrl);
        card["capabilities"] = new Dictionary<string, object?>
        {
            ["streaming"] = false,
            ["pushNotifications"] = false,
            ["extendedAgentCard"] = true // 认证后可取回含权限范围的扩展卡片
        };
        card["skills"] = new object[]
        {
            Skill(SkillKnowledgeQa, "企业知识库检索问答",
                "在调用者有权访问的知识库中做语义检索并回答；可见范围由服务端按认证身份决定。",
                ["knowledge", "rag", "qa"]),
            Skill(SkillQueryLedger, "企业台账查询",
                "按条件精确查询 Excel 台账数据；可见范围由服务端按认证身份决定。",
                ["ledger", "excel", "query"])
        };
        card["securitySchemes"] = new Dictionary<string, object?>
        {
            [SecuritySchemeName] = new Dictionary<string, object?>
            {
                ["http"] = new Dictionary<string, object?>
                {
                    ["scheme"] = "bearer",
                    ["bearerFormat"] = "JWT 或服务间 API Key"
                }
            }
        };
        card["securityRequirements"] = new object[]
        {
            new Dictionary<string, object?> { [SecuritySchemeName] = Array.Empty<string>() }
        };
        return JsonSerializer.Serialize(card, JsonOpts);
    }

    /// <summary>
    /// 扩展卡片：仅在认证后返回。visibleKbs 为 null 表示管理员（全部库）；
    /// 空列表表示用户尚未被授权任何知识库。把动态权限写进 skill 描述与扩展声明。
    /// </summary>
    public static string BuildExtendedCard(
        A2aOptions options, string baseUrl, List<KnowledgeBaseBrief>? visibleKbs, bool isAdmin)
    {
        var card = BaseCard(options, baseUrl);
        card["capabilities"] = new Dictionary<string, object?>
        {
            ["streaming"] = false,
            ["pushNotifications"] = false,
            ["extendedAgentCard"] = true,
            ["extensions"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["uri"] = "https://smartkb.local/a2a/extensions/visible-kb-scope/v1",
                    ["description"] = "扩展卡片按认证身份声明可见知识库范围",
                    ["required"] = false
                }
            }
        };

        var scopeText = FormatScope(visibleKbs, isAdmin);
        card["skills"] = new object[]
        {
            Skill(SkillKnowledgeQa, "企业知识库检索问答",
                $"在调用者有权访问的知识库中做语义检索并回答。当前身份可见范围：{scopeText}",
                ["knowledge", "rag", "qa"]),
            Skill(SkillQueryLedger, "企业台账查询",
                $"按条件精确查询 Excel 台账数据。当前身份可见范围：{scopeText}",
                ["ledger", "excel", "query"])
        };
        card["securitySchemes"] = new Dictionary<string, object?>
        {
            [SecuritySchemeName] = new Dictionary<string, object?>
            {
                ["http"] = new Dictionary<string, object?>
                {
                    ["scheme"] = "bearer",
                    ["bearerFormat"] = "JWT 或服务间 API Key"
                }
            }
        };
        card["securityRequirements"] = new object[]
        {
            new Dictionary<string, object?> { [SecuritySchemeName] = Array.Empty<string>() }
        };
        // 结构化扩展声明：便于调用方程序化读取，而不必解析自然语言描述
        card["x-smartkb-visible-kbs"] = isAdmin
            ? new Dictionary<string, object?> { ["all"] = true }
            : new Dictionary<string, object?>
            {
                ["all"] = false,
                ["kbs"] = (visibleKbs ?? []).Select(k => new Dictionary<string, object?>
                {
                    ["id"] = k.Id, ["name"] = k.Name
                }).ToArray()
            };
        return JsonSerializer.Serialize(card, JsonOpts);
    }

    /// <summary>根据配置与当前请求生成卡片里声明的服务地址</summary>
    public static string ResolveBaseUrl(A2aOptions options, HttpContext http)
    {
        if (!string.IsNullOrWhiteSpace(options.PublicBaseUrl))
            return options.PublicBaseUrl.TrimEnd('/');
        return $"{http.Request.Scheme}://{http.Request.Host}";
    }

    private static Dictionary<string, object?> BaseCard(A2aOptions options, string baseUrl) => new()
    {
        ["name"] = options.AgentName,
        ["description"] = options.AgentDescription,
        ["version"] = AgentVersion,
        ["supportedInterfaces"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["url"] = baseUrl.TrimEnd('/') + JsonRpcRoute,
                ["protocolBinding"] = "JSONRPC",
                ["protocolVersion"] = ProtocolVersion
            }
        },
        ["defaultInputModes"] = new[] { "text/plain" },
        ["defaultOutputModes"] = new[] { "text/plain" }
    };

    private static Dictionary<string, object?> Skill(
        string id, string name, string description, string[] tags) => new()
    {
        ["id"] = id, ["name"] = name, ["description"] = description, ["tags"] = tags
    };

    private static string FormatScope(List<KnowledgeBaseBrief>? visibleKbs, bool isAdmin)
    {
        if (isAdmin || visibleKbs is null) return "管理员：全部知识库";
        if (visibleKbs.Count == 0) return "尚未被授权任何知识库";
        return string.Join("、", visibleKbs.Select(k => $"{k.Id}={k.Name}"));
    }
}
