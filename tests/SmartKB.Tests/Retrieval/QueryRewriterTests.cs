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

    [Fact]
    public async Task 有历史时_调用模型并返回改写结果()
    {
        var client = new StubChatClient(_ => "“XK7136 铣床主轴轴承的更换周期是多久？”");
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("这个轴承的更换周期是多久？", History, TestContext.Current.CancellationToken);

        Assert.Equal("XK7136 铣床主轴轴承的更换周期是多久？", result);
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task 没有历史时_不调模型_原样返回()
    {
        var client = new StubChatClient(_ => "不应该被调用");
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("第一问", [], TestContext.Current.CancellationToken);

        Assert.Equal("第一问", result);
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public async Task 请求结构_系统提示词在前_历史取最近几条_最后的问题在末尾()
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

    [Fact]
    public async Task 调用参数_不带工具_温度0_输出上限很低()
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

    [Theory]
    [InlineData("XK7136 铣床主轴轴承的更换周期是多久？", "XK7136 铣床主轴轴承的更换周期是多久？")]
    [InlineData("  改写后的问题  ", "改写后的问题")]
    [InlineData("问题：主轴轴承的更换周期", "主轴轴承的更换周期")]
    [InlineData("\"主轴轴承的更换周期\"", "主轴轴承的更换周期")]
    [InlineData("「主轴轴承的更换周期」", "主轴轴承的更换周期")]
    public void 输出清理_去空白前缀和引号(string raw, string expected)
    {
        Assert.Equal(expected, QueryRewriter.Clean(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("先分析一下上文\n再给出问题")]
    public void 输出不可用_视为失败(string? raw)
    {
        Assert.Equal(string.Empty, QueryRewriter.Clean(raw));
    }

    [Fact]
    public void 输出超过长度上限_视为失败()
    {
        Assert.Equal(string.Empty, QueryRewriter.Clean(new string('问', QueryRewriter.MaxResultLength + 1)));
    }

    [Theory]
    [InlineData("")]          // 空输出
    [InlineData("先分析一下\n再给问题")] // 多行
    public async Task 模型输出不可用_回退原句(string modelOutput)
    {
        var client = new StubChatClient(_ => modelOutput);
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("这个轴承的更换周期？", History, TestContext.Current.CancellationToken);

        Assert.Equal("这个轴承的更换周期？", result);
    }

    [Fact]
    public async Task 模型报错_回退原句_不向上抛()
    {
        var client = new StubChatClient(_ => throw new HttpRequestException("模型服务不可用"));
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("追问", History, TestContext.Current.CancellationToken);

        Assert.Equal("追问", result);
    }

    [Fact]
    public async Task 改写超时_回退原句()
    {
        var client = new StubChatClient(_ => throw new OperationCanceledException("超时"));
        var rewriter = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync("追问", History, CancellationToken.None);

        Assert.Equal("追问", result);
    }

    [Fact]
    public async Task 用户取消_向上传递_不当成改写失败()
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

    [Fact]
    public void 计数_只报行数()
    {
        var text = Format("count", null, new LedgerAggregateResult(123, 0, null, null, null, null));

        Assert.Equal("满足条件的台账共 123 行", text);
    }

    [Fact]
    public void 没有数据时_如实说明()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(0, 0, null, null, null, null));

        Assert.Equal("（台账中无满足条件的数据）", text);
    }

    [Fact]
    public void 合计_全部是数字时_不提示跳过()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(10, 10, 45000.5m, 4500.05m, "100", "9000"));

        Assert.Equal("字段「金额」在 10 行上的合计为 45000.5", text);
    }

    [Fact]
    public void 合计_有非数字行时_如实说明未计入()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(10, 8, 45000m, 5625m, "100", "9000"));

        Assert.Equal("字段「金额」在 8 行上的合计为 45000（另有 2 行该字段不是数字，未计入）", text);
    }

    [Fact]
    public void 平均和最值_带上字段名()
    {
        var avg = Format("avg", "金额", new LedgerAggregateResult(3, 3, 300m, 100m, "50", "150"));
        var min = Format("min", "金额", new LedgerAggregateResult(3, 3, 300m, 100m, "50", "150"));
        var max = Format("max", "金额", new LedgerAggregateResult(3, 3, 300m, 100m, "50", "150"));

        Assert.Equal("字段「金额」在 3 行上的平均值为 100", avg);
        Assert.Equal("字段「金额」的最小值为 50", min);
        Assert.Equal("字段「金额」的最大值为 150", max);
    }

    [Fact]
    public void 没有一行是数字时_合计显示零并说明()
    {
        var text = Format("sum", "金额", new LedgerAggregateResult(4, 0, null, null, "待定", "面议"));

        Assert.Equal("字段「金额」在 0 行上的合计为 0（另有 4 行该字段不是数字，未计入）", text);
    }

    [Fact]
    public void 默认系统提示词_要求聚合时交给工具而不是自己加()
    {
        Assert.Contains("传 aggregate", RagDefaults.SystemPrompt);
    }
}
