using SmartKB.AI.Tools;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.AgentTools;

/// <summary>工具知识库范围（v1.6）：空 = 不限制；解析失败直接拒绝，坏配置不静默放开</summary>
public class ToolKbScopeTests
{
    // 未指定范围时允许访问所有知识库。
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("[]")]
    public void EmptyScope_AllowsAllKnowledgeBases(string? json)
    {
        Assert.Empty(AgentToolValidator.ParseAllowedKbIds(json));
    }

    // 合法数组，解析去重。
    [Fact]
    public void ScopeParsing_DeduplicatesValidIds()
    {
        var ids = AgentToolValidator.ParseAllowedKbIds("[1, 3, 3, 7]");
        Assert.Equal([1L, 3L, 7L], ids);
    }

    // 配置无效时抛出带有可读说明的异常。
    [Theory]
    [InlineData("[0]")]
    [InlineData("[-1]")]
    [InlineData("[1.5]")]
    [InlineData("[\"1\"]")]
    [InlineData("{}")]
    [InlineData("[1,")]
    public void InvalidScope_ThrowsReadableException(string json)
    {
        Assert.ThrowsAny<Exception>(() => AgentToolValidator.ParseAllowedKbIds(json));
    }

    // 超过上限，校验拒绝。
    [Fact]
    public void ScopeValidation_RejectsTooManyIds()
    {
        var tooMany = Enumerable.Range(1, AgentToolValidator.MaxAllowedKbIds + 1)
            .Select(i => (long)i).ToList();
        var def = Def(tooMany);
        var ex = Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(def));
        Assert.Contains("知识库范围", ex.Message);
    }

    // 实体映射，带范围字段。
    [Fact]
    public void EntityMapping_PreservesKnowledgeBaseScope()
    {
        var entity = new AgentTool
        {
            Id = 9, Name = "query_erp", DisplayName = "ERP", Description = "查 ERP",
            HttpMethod = "GET", UrlTemplate = "https://erp.internal/api/x",
            ParametersJson = "[]", AllowedKbIdsJson = "[2,4]"
        };
        var def = AgentToolRegistry.FromEntity(entity);
        Assert.Equal([2L, 4L], def.AllowedKbIds);
    }

    private static AgentToolDefinition Def(IReadOnlyList<long> kbIds) => new(
        1, "query_erp", "ERP", "查 ERP", "GET", "https://erp.internal/api/x", null,
        [], AllowedKbIds: kbIds);
}
