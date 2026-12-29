using Microsoft.Extensions.AI;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.AI.Cost;
using Xunit;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SmartKB.Tests.Cost;

/// <summary>
/// 成本账本：所有模型调用（问答/改写/评测/裁判/测试）统一经 MeteredChatClient 记账。
/// 这一组测试先于实现写下，锁定「每次调用一条账」的核心不变量。
/// </summary>
public class CostLedgerTests
{
    private static readonly ModelPriceRule Glm =
        new("glm-4", 2m, 6m, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    [Fact]
    public async Task NonStreamingCall_RecordsOneEntry_WithCategoryTokensAndCostSnapshot()
    {
        var recorded = new List<AiCostEntry>();
        var inner = new StubChatClient(
            new ChatResponse(new AiChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = "glm-4.7",
                Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 500, TotalTokenCount = 1500 }
            });
        var client = new MeteredChatClient(
            inner,
            (e, _) => { recorded.Add(e); return Task.CompletedTask; },
            (_, _) => Glm,
            "glm-4.7");

        using (CostContext.Scope(new CostTags(CostCategory.Rewrite, UserId: 7, SessionId: 3, KnowledgeBaseScope: "1,2")))
        {
            await client.GetResponseAsync([new AiChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);
        }

        var entry = Assert.Single(recorded);
        Assert.Equal(CostCategory.Rewrite, entry.Category);
        Assert.Equal("glm-4.7", entry.Model);
        Assert.Equal(7, entry.UserId);
        Assert.Equal(3, entry.SessionId);
        Assert.Equal("1,2", entry.KnowledgeBaseScope);
        Assert.Equal(1000, entry.InputTokens);
        Assert.Equal(500, entry.OutputTokens);
        Assert.Equal(1500, entry.TotalTokens);
        Assert.Equal(2m, entry.InputPricePerMTok);
        Assert.Equal(6m, entry.OutputPricePerMTok);
        // 1000/1e6*2 + 500/1e6*6 = 0.002 + 0.003 = 0.005
        Assert.Equal(0.005m, entry.CostCny);
        Assert.True(entry.Success);
    }

    [Fact]
    public async Task StreamingCall_RecordsOneEntry_FromUsageContent()
    {
        var recorded = new List<AiCostEntry>();
        var inner = new StubChatClient(streamUpdates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, "hel"),
            new ChatResponseUpdate(ChatRole.Assistant, "lo"),
            new ChatResponseUpdate
            {
                Contents = [new UsageContent(new UsageDetails
                {
                    InputTokenCount = 2000, OutputTokenCount = 100, TotalTokenCount = 2100
                })]
            }
        ]);
        var client = new MeteredChatClient(
            inner,
            (e, _) => { recorded.Add(e); return Task.CompletedTask; },
            (_, _) => Glm,
            "glm-4.7");

        using (CostContext.Scope(new CostTags(CostCategory.Chat, UserId: 9, SessionId: 11, KnowledgeBaseScope: "all")))
        {
            var text = "";
            await foreach (var u in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken))
                text += u.Text;
            Assert.Equal("hello", text);
        }

        var entry = Assert.Single(recorded);
        Assert.Equal(CostCategory.Chat, entry.Category);
        Assert.Equal(2000, entry.InputTokens);
        Assert.Equal(100, entry.OutputTokens);
        Assert.Equal(2100, entry.TotalTokens);
        // 2000/1e6*2 + 100/1e6*6 = 0.004 + 0.0006 = 0.0046
        Assert.Equal(0.0046m, entry.CostCny);
    }

    [Fact]
    public async Task FailedCall_StillRecordsEntry_WithNullTokensAndFailure()
    {
        var recorded = new List<AiCostEntry>();
        var inner = new StubChatClient(throwOnCall: true);
        var client = new MeteredChatClient(
            inner,
            (e, _) => { recorded.Add(e); return Task.CompletedTask; },
            (_, _) => Glm,
            "glm-4.7");

        using (CostContext.Scope(new CostTags(CostCategory.EvalJudge)))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.GetResponseAsync([new AiChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken));
        }

        var entry = Assert.Single(recorded);
        Assert.Equal(CostCategory.EvalJudge, entry.Category);
        Assert.False(entry.Success);
        Assert.Null(entry.CostCny);
        Assert.True(entry.DurationMs >= 0);
    }

    [Fact]
    public async Task NoPriceConfigured_RecordsTokensButNullCost()
    {
        var recorded = new List<AiCostEntry>();
        var inner = new StubChatClient(
            new ChatResponse(new AiChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = "glm-4.7",
                Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 500 }
            });
        var client = new MeteredChatClient(
            inner,
            (e, _) => { recorded.Add(e); return Task.CompletedTask; },
            (_, _) => null,
            "glm-4.7");

        await client.GetResponseAsync([new AiChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(recorded);
        Assert.Equal(1000, entry.InputTokens);
        Assert.Null(entry.InputPricePerMTok);
        Assert.Null(entry.CostCny);
        Assert.Equal(CostCategory.Unknown, entry.Category);
    }

    [Fact]
    public void CostCalculator_ResolvePrefersExactThenLongestPrefixThenWildcard()
    {
        var rules = new[]
        {
            new ModelPriceRule("*", 1m, 1m),
            new ModelPriceRule("glm-4", 2m, 6m),
            new ModelPriceRule("glm-4.7", 3m, 9m),
        };
        var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(3m, CostCalculator.Resolve(rules, "glm-4.7", at)!.InputPricePerMTok);
        Assert.Equal(2m, CostCalculator.Resolve(rules, "glm-4.5", at)!.InputPricePerMTok);
        Assert.Equal(1m, CostCalculator.Resolve(rules, "qwen3:14b", at)!.InputPricePerMTok);
    }

    [Fact]
    public void CostCalculator_EffectiveFromExcludesFutureRules()
    {
        var rules = new[]
        {
            new ModelPriceRule("m", 2m, 6m, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            new ModelPriceRule("m", 5m, 15m, new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc)),
        };
        Assert.Equal(2m, CostCalculator.Resolve(rules, "m", new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc))!.InputPricePerMTok);
        Assert.Equal(5m, CostCalculator.Resolve(rules, "m", new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc))!.InputPricePerMTok);
    }

    [Fact]
    public void CostCalculator_UnknownTokensNeverFakesZeroCost()
    {
        var (cost, inPrice, outPrice) = CostCalculator.Calculate(null, 500, Glm);
        Assert.Null(cost);
        Assert.Equal(2m, inPrice);
        Assert.Equal(6m, outPrice);
    }

    private sealed class StubChatClient : IChatClient
    {
        private readonly ChatResponse? _response;
        private readonly IReadOnlyList<ChatResponseUpdate>? _streamUpdates;
        private readonly bool _throwOnCall;

        public StubChatClient(
            ChatResponse? response = null,
            IReadOnlyList<ChatResponseUpdate>? streamUpdates = null,
            bool throwOnCall = false)
        {
            _response = response;
            _streamUpdates = streamUpdates;
            _throwOnCall = throwOnCall;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<AiChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (_throwOnCall) throw new InvalidOperationException("模型服务不可用");
            return Task.FromResult(_response ?? new ChatResponse(new AiChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<AiChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_throwOnCall) throw new InvalidOperationException("模型服务不可用");
            foreach (var u in _streamUpdates ?? [])
            {
                await Task.Yield();
                yield return u;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
