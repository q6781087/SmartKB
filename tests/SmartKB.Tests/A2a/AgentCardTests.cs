using System.Text.Json;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Persistence;
using SmartKB.Api.A2a;

namespace SmartKB.Tests.A2a;

/// <summary>
/// A2A Agent Card（v1.0）：公开卡片的静态声明 vs 扩展卡片的动态权限。
/// 核心不变量：公开卡片绝不含任何知识库 Id/Name，扩展卡片才按身份裁剪可见范围。
/// </summary>
public class AgentCardTests
{
    private static readonly A2aOptions Options = new()
    {
        AgentName = "SmartKB 测试智能体",
        AgentDescription = "企业知识库问答智能体"
    };
    private const string BaseUrl = "https://kb.example.com";

    // 公开卡片满足 v1.0 必填字段与协议声明
    [Fact]
    public void PublicCard_HasRequiredV10FieldsAndDeclaresExtendedAgentCard()
    {
        using var doc = JsonDocument.Parse(AgentCardBuilder.BuildPublicCard(Options, BaseUrl));
        var card = doc.RootElement;

        Assert.Equal("SmartKB 测试智能体", card.GetProperty("name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(card.GetProperty("description").GetString()));
        Assert.Equal(AgentCardBuilder.AgentVersion, card.GetProperty("version").GetString());
        Assert.True(card.GetProperty("capabilities").GetProperty("extendedAgentCard").GetBoolean());
        Assert.False(card.GetProperty("capabilities").GetProperty("streaming").GetBoolean());
        Assert.False(card.GetProperty("capabilities").GetProperty("pushNotifications").GetBoolean());

        var iface = card.GetProperty("supportedInterfaces")[0];
        Assert.Equal(BaseUrl + "/a2a", iface.GetProperty("url").GetString());
        Assert.Equal("JSONRPC", iface.GetProperty("protocolBinding").GetString());
        Assert.Equal("1.0", iface.GetProperty("protocolVersion").GetString());

        Assert.True(card.GetProperty("securitySchemes").TryGetProperty("bearer", out _));
        Assert.Equal(2, card.GetProperty("skills").GetArrayLength());
    }

    // 核心不变量：公开卡片绝不泄露任何知识库清单（无论名称还是扩展字段）
    [Fact]
    public void PublicCard_ContainsNoKnowledgeBaseScope()
    {
        var json = AgentCardBuilder.BuildPublicCard(Options, BaseUrl);
        Assert.DoesNotContain("x-smartkb-visible-kbs", json);
        Assert.DoesNotContain("可见范围", json);
        Assert.DoesNotContain("知识库：", json);
    }

    // 扩展卡片：管理员声明全部库，不枚举具体 Id/Name
    [Fact]
    public void ExtendedCard_AdminDeclaresAllWithoutListingKbs()
    {
        var briefs = new List<KnowledgeBaseBrief> { new(10, "设备库"), new(20, "合同库") };
        using var doc = JsonDocument.Parse(
            AgentCardBuilder.BuildExtendedCard(Options, BaseUrl, briefs, isAdmin: true));
        var card = doc.RootElement;

        var ext = card.GetProperty("x-smartkb-visible-kbs");
        Assert.True(ext.GetProperty("all").GetBoolean());
        Assert.False(ext.TryGetProperty("kbs", out _));
        Assert.Contains("全部知识库", card.GetProperty("skills")[0].GetProperty("description").GetString());
    }

    // 扩展卡片：普通用户只声明自己被授权的两个库
    [Fact]
    public void ExtendedCard_UserDeclaresOnlyAccessibleKbs()
    {
        var briefs = new List<KnowledgeBaseBrief> { new(10, "设备库"), new(20, "合同库") };
        using var doc = JsonDocument.Parse(
            AgentCardBuilder.BuildExtendedCard(Options, BaseUrl, briefs, isAdmin: false));
        var card = doc.RootElement;

        var ext = card.GetProperty("x-smartkb-visible-kbs");
        Assert.False(ext.GetProperty("all").GetBoolean());
        var kbs = ext.GetProperty("kbs").EnumerateArray().ToList();
        Assert.Equal(2, kbs.Count);
        Assert.Equal(10L, kbs[0].GetProperty("id").GetInt64());
        Assert.Equal("设备库", kbs[0].GetProperty("name").GetString());
        Assert.Equal(20L, kbs[1].GetProperty("id").GetInt64());
        Assert.Contains("10=设备库", card.GetProperty("skills")[0].GetProperty("description").GetString());
    }

    // 扩展卡片：无授权用户明确声明"尚未被授权任何知识库"，而不是空数组让人误以为全部
    [Fact]
    public void ExtendedCard_NoPermissionDeclaresEmptyScopeExplicitly()
    {
        using var doc = JsonDocument.Parse(
            AgentCardBuilder.BuildExtendedCard(Options, BaseUrl, [], isAdmin: false));
        var card = doc.RootElement;

        var ext = card.GetProperty("x-smartkb-visible-kbs");
        Assert.False(ext.GetProperty("all").GetBoolean());
        Assert.Equal(0, ext.GetProperty("kbs").GetArrayLength());
        Assert.Contains("尚未被授权任何知识库", card.GetProperty("skills")[0].GetProperty("description").GetString());
    }

    // 公开卡片与扩展卡片按同一 baseUrl 指向同一个服务端点
    [Fact]
    public void PublicAndExtendedCard_ShareSameInterfaceUrl()
    {
        using var pub = JsonDocument.Parse(AgentCardBuilder.BuildPublicCard(Options, BaseUrl));
        using var ext = JsonDocument.Parse(
            AgentCardBuilder.BuildExtendedCard(Options, BaseUrl, [], isAdmin: false));
        Assert.Equal(
            pub.RootElement.GetProperty("supportedInterfaces")[0].GetProperty("url").GetString(),
            ext.RootElement.GetProperty("supportedInterfaces")[0].GetProperty("url").GetString());
    }
}
