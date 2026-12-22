using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartKB.AI.Agent;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Retrieval;
using SmartKB.Abstractions.Domain.Enums;

namespace SmartKB.Tests.Retrieval;

/// <summary>追问改写器：只在有历史时调用；任何不可用情况都回退原句</summary>
public class QueryRewriterTests
{
    private static readonly List<(ChatMessageRole Role, string Content)> History =
    [
        (ChatMessageRole.User, "XK7136 铣床的主轴轴承是什么型号？"),
        (ChatMessageRole.Assistant, "型号是 7014C。……【来源：《设备手册》第12段】")
    ];

    // 有历史时，调用模型并返回改写结果。
    [Fact]
    public async Task RewriteWithHistory_ReturnsModelOutput()
    {
        var client = new StubChatClient(_ => "“XK7136 铣床主轴轴承的更换周期是多久？”");
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("这个轴承的更换周期是多久？", History, TestContext.Current.CancellationToken);

        Assert.Equal("XK7136 铣床主轴轴承的更换周期是多久？", result);
        Assert.Equal(1, client.Calls);
    }

    // 没有历史时，不调模型，原样返回。
    [Fact]
    public async Task RewriteWithoutHistory_SkipsModelAndPreservesQuestion()
    {
        var client = new StubChatClient(_ => "不应该被调用");
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("第一问", [], TestContext.Current.CancellationToken);

        Assert.Equal("第一问", result);
        Assert.Equal(0, client.Calls);
    }

    // 请求以系统提示词开头，接着是最近几条历史消息，最后是当前问题。
    [Fact]
    public async Task RewriteRequest_OrdersSystemPromptRecentHistoryAndQuestion()
    {
        IReadOnlyList<ChatMessage>? sent = null;
        var client = new StubChatClient(m => { sent = m; return "改写后"; });
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var longHistory = Enumerable.Range(1, 12)
            .Select(i => (i % 2 == 1 ? ChatMessageRole.User : ChatMessageRole.Assistant, $"消息{i}"))
            .ToList();

        await rewriter.RewriteAsync("最后的问题", longHistory, TestContext.Current.CancellationToken);

        Assert.NotNull(sent);
        Assert.Equal(ChatRole.System, sent![0].Role);
        // 系统提示词 + 最近 6 条历史 + 最后的问题
        Assert.Equal(1 + QueryRewriter.MaxHistoryMessages + 1, sent.Count);
        Assert.Equal("消息7", sent[1].Text);
        Assert.Equal("最后的问题：最后的问题", sent[^1].Text);
        Assert.Equal(ChatRole.User, sent[^1].Role);
    }

    // 改写请求不携带工具，温度设为 0，并限制输出长度。
    [Fact]
    public async Task RewriteOptions_UseZeroTemperatureLowTokenLimitAndNoTools()
    {
        ChatOptions? captured = null;
        var client = new StubChatClient(_ => "改写后") { OnOptions = o => captured = o };
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        await rewriter.RewriteAsync("追问", History, TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Null(captured!.Tools);
        Assert.Equal(0f, captured.Temperature);
        Assert.Equal(QueryRewriter.MaxOutputTokens, captured.MaxOutputTokens);
    }

    // 输出清理，去空白前缀和引号。
    [Theory]
    [InlineData("XK7136 铣床主轴轴承的更换周期是多久？", "XK7136 铣床主轴轴承的更换周期是多久？")]
    [InlineData("  改写后的问题  ", "改写后的问题")]
    [InlineData("问题：主轴轴承的更换周期", "主轴轴承的更换周期")]
    [InlineData("\"主轴轴承的更换周期\"", "主轴轴承的更换周期")]
    [InlineData("「主轴轴承的更换周期」", "主轴轴承的更换周期")]
    public void OutputCleanup_RemovesWhitespacePrefixesAndQuotes(string raw, string expected)
    {
        Assert.Equal(expected, QueryRewriter.Clean(raw));
    }

    // 输出不可用，视为失败。
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("先分析一下上文\n再给出问题")]
    public void OutputValidation_RejectsUnusableText(string? raw)
    {
        Assert.Equal(string.Empty, QueryRewriter.Clean(raw));
    }

    // 输出超过长度上限，视为失败。
    [Fact]
    public void OutputValidation_RejectsExcessiveLength()
    {
        Assert.Equal(string.Empty, QueryRewriter.Clean(new string('问', QueryRewriter.MaxResultLength + 1)));
    }

    // 模型输出不可用，回退原句。
    [Theory]
    [InlineData("")]          // 空输出
    [InlineData("先分析一下\n再给问题")] // 多行
    public async Task InvalidModelOutput_RestoresOriginalQuestion(string modelOutput)
    {
        var client = new StubChatClient(_ => modelOutput);
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("这个轴承的更换周期？", History, TestContext.Current.CancellationToken);

        Assert.Equal("这个轴承的更换周期？", result);
    }

    // 模型报错，回退原句，不向上抛。
    [Fact]
    public async Task ModelError_RestoresOriginalQuestionWithoutThrowing()
    {
        var client = new StubChatClient(_ => throw new HttpRequestException("模型服务不可用"));
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("追问", History, TestContext.Current.CancellationToken);

        Assert.Equal("追问", result);
    }

    // 改写超时，回退原句。
    [Fact]
    public async Task RewriteTimeout_RestoresOriginalQuestion()
    {
        var client = new StubChatClient(_ => throw new OperationCanceledException("超时"));
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("追问", History, CancellationToken.None);

        Assert.Equal("追问", result);
    }

    // 用户取消，向上传递，不当成改写失败。
    [Fact]
    public async Task UserCancellation_PropagatesWithoutFallback()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var client = new StubChatClient(_ => throw new OperationCanceledException(cts.Token));
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            rewriter.RewriteAsync("追问", History, cts.Token));
    }

    private sealed class StubChatClient(Func<IReadOnlyList<ChatMessage>, string?> respond) : IChatClient
    {
        public int Calls { get; private set; }
        public Action<ChatOptions>? OnOptions { get; init; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            if (options is not null) OnOptions?.Invoke(options);
            var text = respond(messages.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text ?? string.Empty)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}

/// <summary>台账聚合结果给模型看的文本</summary>
public class LedgerAggregateFormatTests
{
    private static string Format(string aggregate, string? field, LedgerAggregateResult r) =>
        ChatOrchestrator.FormatAggregate(r, aggregate, field);

    // 计数结果只报告行数。
    [Fact]
    public void CountSummary_ReportsOnlyRowCount()
    {
        var text = Format("count", null, new LedgerAggregateResult(123, 0, null, null, null, null));

        Assert.Equal("满足条件的台账共 123 行", text);
    }

    // 没有数据时，如实说明。
    [Fact]
    public void EmptyResult_ReportsNoData()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(0, 0, null, null, null, null));

        Assert.Equal("（台账中无满足条件的数据）", text);
    }

    // 参与合计的值均为数字时，不显示跳过提示。
    [Fact]
    public void NumericSum_OmitsSkippedRowWarning()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(10, 10, 45000.5m, 4500.05m, "100", "9000"));

        Assert.Equal("字段「金额」在 10 行上的合计为 45000.5", text);
    }

    // 合计时若跳过非数字行，明确说明这些行未计入结果。
    [Fact]
    public void MixedSum_ReportsExcludedNonNumericRows()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(10, 8, 45000m, 5625m, "100", "9000"));

        Assert.Equal("字段「金额」在 8 行上的合计为 45000（另有 2 行该字段不是数字，未计入）", text);
    }

    // 平均和最值，带上字段名。
    [Fact]
    public void AverageAndExtremes_IncludeFieldName()
    {
        var avg = Format("avg", "金额", new LedgerAggregateResult(3, 3, 300m, 100m, "50", "150"));
        var min = Format("min", "金额", new LedgerAggregateResult(3, 3, 300m, 100m, "50", "150"));
        var max = Format("max", "金额", new LedgerAggregateResult(3, 3, 300m, 100m, "50", "150"));

        Assert.Equal("字段「金额」在 3 行上的平均值为 100", avg);
        Assert.Equal("字段「金额」的最小值为 50", min);
        Assert.Equal("字段「金额」的最大值为 150", max);
    }

    // 没有一行是数字时，合计显示零并说明。
    [Fact]
    public void NonNumericSum_ExplainsZeroResult()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(4, 0, null, null, "待定", "面议"));

        Assert.Equal("字段「金额」在 0 行上的合计为 0（另有 4 行该字段不是数字，未计入）", text);
    }

    // 默认系统提示词，要求聚合时交给工具而不是自己加。
    [Fact]
    public void DefaultPrompt_DelegatesAggregationToTools()
    {
        Assert.Contains("传 aggregate", RagDefaults.SystemPrompt);
    }
}
