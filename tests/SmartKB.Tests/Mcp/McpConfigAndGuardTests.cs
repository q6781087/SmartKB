using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Tools;
using SmartKB.AI.Mcp;
using Xunit;

namespace SmartKB.Tests.Mcp;

/// <summary>
/// MCP 双向的边界护栏（不连数据库、不连外部 Server，纯配置与策略）：
/// 1. 保留名单是单一真相源，大小写变体不能绕过；
/// 2. 外部 Server 配置的解析对坏数据宽容，不让一条写错的配置拖垮问答；
/// 3. 未配置任何外部 Server 或鉴权头缺值时，客户端工具源安静返回空，不发起裸连。
/// </summary>
public class McpConfigAndGuardTests
{
    [Theory]
    [InlineData("search_knowledge")]
    [InlineData("SEARCH_KNOWLEDGE")]
    [InlineData("Query_Ledger")]
    [InlineData(" search_knowledge ")]
    public void ReservedNames_AreCaseInsensitive(string name)
    {
        Assert.True(ToolPolicy.ConflictsWithBuiltIn(name));
    }

    [Theory]
    [InlineData("query_device")]
    [InlineData("search_knowledge_v2")]
    [InlineData("erp_lookup")]
    public void NormalNames_DoNotConflict(string name)
    {
        Assert.False(ToolPolicy.ConflictsWithBuiltIn(name));
    }

    [Fact]
    public void ParseAll_DropsInvalidEntriesButKeepsValidOnes()
    {
        var json = """
        [
          {"name":"erp","url":"https://mcp.erp.internal/mcp"},
          {"name":"bad-scheme","url":"file:///etc/passwd"},
          {"name":"no-url","url":""},
          {"name":"","url":"https://example.com/mcp"}
        ]
        """;
        var list = McpClientServerConfig.ParseAll(json);
        var item = Assert.Single(list);
        Assert.Equal("erp", item.Name);
        Assert.Equal("https://mcp.erp.internal/mcp", item.Url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    public void ParseAll_ReturnsEmptyOnBadInput(string? json)
    {
        Assert.Empty(McpClientServerConfig.ParseAll(json));
    }

    [Fact]
    public async Task Provider_ReturnsEmptyWhenNoServersConfigured()
    {
        using var provider = new McpClientToolProvider(
            Options.Create(new McpOptions()), NullLogger<McpClientToolProvider>.Instance);
        Assert.Empty(await provider.GetToolsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Provider_SkipsServerWithMissingAuthSecret()
    {
        // 声明了 AuthEnvVar 但环境变量不存在：应跳过而不是裸连
        var envVar = "SMARTKB_TEST_MCP_SECRET_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envVar, null);
        try
        {
            var options = new McpOptions
            {
                ClientServersJson = $$"""
                [{"name":"erp","url":"https://mcp.erp.internal/mcp","authHeaderName":"Authorization","authEnvVar":"{{envVar}}"}]
                """
            };
            using var provider = new McpClientToolProvider(
                Options.Create(options), NullLogger<McpClientToolProvider>.Instance);
            Assert.Empty(await provider.GetToolsAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
        }
    }
}
