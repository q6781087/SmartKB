using Microsoft.Extensions.Logging.Abstractions;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;
using Microsoft.Extensions.AI;
using SmartKB.Abstractions.Evaluation;
using SmartKB.AI.Evaluation;

namespace SmartKB.Tests.Evaluation;

/// <summary>
/// 关键词判定是回答层判分里唯一完全确定的一层——它错了，裁判模型再准也救不回来。
/// </summary>
public class KeywordJudgeTests
{
    [Fact]
    public void 关键词全部出现_判通过()
    {
        var (hits, missing) = KeywordJudge.Evaluate(
            "主轴承的更换周期为 6 个月，需同步检查润滑。", ["更换周期", "润滑"]);

        Assert.Equal(["更换周期", "润滑"], hits);
        Assert.Empty(missing);
        Assert.True(KeywordJudge.IsPass(missing));
    }

    [Fact]
    public void 缺失关键词_不通过_缺失清单完整()
    {
        var (hits, missing) = KeywordJudge.Evaluate(
            "主轴承的更换周期为 6 个月。", ["更换周期", "润滑", "扭矩"]);

        Assert.Equal(["更换周期"], hits);
        Assert.Equal(["润滑", "扭矩"], missing);
        Assert.False(KeywordJudge.IsPass(missing));
    }

    [Fact]
    public void 大小写不敏感_型号判定不受大小写影响()
    {
        var (_, missing) = KeywordJudge.Evaluate(
            "适用型号为 SKF-6204。", ["skf-6204"]);

        Assert.Empty(missing);
    }

    [Fact]
    public void 带空格或空串的关键词_清洗后参与判定()
    {
        // 源头已 Trim，纯函数再兜一层：" 更换 " 带空格存进来不该永远判不中
        var (hits, missing) = KeywordJudge.Evaluate(
            "更换周期是 6 个月。", [" 更换 ", "", "   ", "保养"]);

        Assert.Equal(["更换"], hits);
        Assert.Equal(["保养"], missing);
    }

    [Fact]
    public void 答案为空或null_全部关键词缺失()
    {
        var (hits, missing) = KeywordJudge.Evaluate(null, ["更换"]);
        Assert.Empty(hits);
        Assert.Equal(["更换"], missing);

        var (hits2, _) = KeywordJudge.Evaluate("", ["更换"]);
        Assert.Empty(hits2);
    }

    [Fact]
    public void 期望关键词为空_视为通过_没有标准不扣分()
    {
        var (_, missing) = KeywordJudge.Evaluate("任意回答", []);
        Assert.True(KeywordJudge.IsPass(missing));
    }
}

/// <summary>
/// 裁判输出解析的守则：宽容到能剥掉代码围栏，严格到 verdict 出白名单就整体拒绝。
/// 拒绝的结果是调用方记 Error——fail-closed 的前提是解析器绝不猜。
/// </summary>
public class JudgeVerdictParserTests
{
    [Fact]
    public void 纯JSON_解析成功()
    {
        var outcome = JudgeVerdictParser.Parse("""{"verdict":"pass","reason":"覆盖全部要点"}""");

        Assert.NotNull(outcome);
        Assert.Equal(AnswerVerdict.Pass, outcome!.Verdict);
        Assert.Equal("覆盖全部要点", outcome.Reason);
    }

    [Fact]
    public void 代码围栏与前后闲话_照常解析()
    {
        var outcome = JudgeVerdictParser.Parse(
            "好的，以下是评判结果：\n```json\n{\"verdict\":\"fail\",\"reason\":\"缺少润滑要点\"}\n```\n以上。");

        Assert.NotNull(outcome);
        Assert.Equal(AnswerVerdict.Fail, outcome!.Verdict);
        Assert.Equal("缺少润滑要点", outcome.Reason);
    }

    [Fact]
    public void verdict大小写归一()
    {
        Assert.Equal(AnswerVerdict.Pass, JudgeVerdictParser.Parse("""{"verdict":"PASS"}""")!.Verdict);
        Assert.Equal(AnswerVerdict.Fail, JudgeVerdictParser.Parse("""{"verdict":" Fail "}""")!.Verdict);
    }

    [Theory]
    [InlineData("""{"verdict":"正确"}""")]        // 白名单外
    [InlineData("""{"verdict":""}""")]            // 空
    [InlineData("这不是 JSON")]                    // 无 JSON
    [InlineData("""{"reason":"没有verdict"}""")]  // 缺字段
    [InlineData("")]                              // 空输出
    public void 不可解析_一律返回null_交由调用方fail_closed(string output)
    {
        Assert.Null(JudgeVerdictParser.Parse(output));
    }

    [Fact]
    public void 截断的JSON_解析失败返回null()
    {
        // 模型输出被 MaxOutputTokens 截断是常见场景：reason 字符串没闭合
        var truncated = "{\"verdict\":\"pass\",\"reason\":\"断在半路";
        Assert.Null(JudgeVerdictParser.Parse(truncated));
    }

    [Fact]
    public void 空理由_归一为null()
    {
        var outcome = JudgeVerdictParser.Parse("""{"verdict":"pass","reason":"  "}""");
        Assert.NotNull(outcome);
        Assert.Null(outcome!.Reason);
    }
}

/// <summary>裁判调用纪律：温度 0、输出上限低、超时短、失败记 Error 不抛</summary>
public class LlmAnswerJudgeTests
{
    [Fact]
    public async Task 模型返回合法JSON_给出结论()
    {
        var client = Make("""{"verdict":"fail","reason":"答非所问"}""");
        var judge = new LlmAnswerJudge(client, NullLogger<LlmAnswerJudge>.Instance);

        var outcome = await judge.JudgeAsync("问题", ["要点"], "答案", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerVerdict.Fail, outcome.Verdict);
        Assert.Equal("答非所问", outcome.Reason);
    }

    [Fact]
    public async Task 裁判调用抛异常_记Error_不上抛()
    {
        var client = Make(_ => throw new HttpRequestException("boom"));
        var judge = new LlmAnswerJudge(client, NullLogger<LlmAnswerJudge>.Instance);

        var outcome = await judge.JudgeAsync("问题", ["要点"], "答案", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerVerdict.Error, outcome.Verdict);
    }

    [Fact]
    public async Task 裁判输出不可解析_记Error_不猜()
    {
        var client = Make("我认为这个答案写得不错");
        var judge = new LlmAnswerJudge(client, NullLogger<LlmAnswerJudge>.Instance);

        var outcome = await judge.JudgeAsync("问题", ["要点"], "答案", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerVerdict.Error, outcome.Verdict);
    }

    [Fact]
    public async Task 外部取消_向上传递()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var client = Make(_ => throw new OperationCanceledException(cts.Token));
        var judge = new LlmAnswerJudge(client, NullLogger<LlmAnswerJudge>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => judge.JudgeAsync("问题", ["要点"], "答案", cts.Token));
    }

    [Fact]
    public async Task 调用参数_温度为0_输出上限200()
    {
        ChatOptions? captured = null;
        var client = new StubJudgeClient(_ => """{"verdict":"pass"}""", capture: o => captured = o);
        var judge = new LlmAnswerJudge(client, NullLogger<LlmAnswerJudge>.Instance);

        await judge.JudgeAsync("问题", [], "答案", TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Equal(0f, captured!.Temperature);
        Assert.Equal(LlmAnswerJudge.MaxOutputTokens, captured.MaxOutputTokens);
    }

    private static StubJudgeClient Make(string respond, Action<ChatOptions>? capture = null) =>
        new(_ => respond, capture);

    private static StubJudgeClient Make(Func<IReadOnlyList<AiChatMessage>, string?> respond) => new(respond);

    private sealed class StubJudgeClient(Func<IReadOnlyList<AiChatMessage>, string?> respond, Action<ChatOptions>? capture = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            capture?.Invoke(options!);
            return Task.FromResult(new ChatResponse(
                new ChatMessage(ChatRole.Assistant, respond(messages.ToList()) ?? string.Empty)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
