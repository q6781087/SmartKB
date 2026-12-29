using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Evaluation;
using SmartKB.AI.Cost;

namespace SmartKB.AI.Evaluation;

/// <summary>
/// 关键词判定：答案文本里是否出现期望关键词。纯函数、完全确定——
/// 它是回答层判分的第一层，能确定的部分绝不交给模型。
/// </summary>
public static class KeywordJudge
{
    /// <summary>
    /// 返回（命中的关键词，缺失的关键词）。关键词先做 Trim 与去空——
    /// 源头虽然校验过，纯函数再兜一层，判定逻辑不依赖存储时的清洗。
    /// 空关键词列表视为全部命中：没有标准就不扣分。
    /// </summary>
    public static (List<string> Hits, List<string> Missing) Evaluate(
        string? answer, IEnumerable<string> keywords)
    {
        var hits = new List<string>();
        var missing = new List<string>();

        foreach (var raw in keywords)
        {
            var keyword = raw.Trim();
            if (keyword.Length == 0) continue;

            if (answer is not null && answer.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                hits.Add(keyword);
            else
                missing.Add(keyword);
        }

        return (hits, missing);
    }

    /// <summary>全部期望关键词都命中即通过（空列表也是通过）</summary>
    public static bool IsPass(IReadOnlyList<string> missing) => missing.Count == 0;
}

/// <summary>
/// 裁判输出的解析器。裁判模型被要求只输出 JSON，但它偶尔会包上代码围栏或解释文字——
/// 解析必须宽容到能把围栏剥掉，又严格到 verdict 不在白名单就整体拒绝。
/// 拒绝的返回 null，调用方记 Error（fail-closed）：解析不出来绝不能当成"答对"。
/// </summary>
public static class JudgeVerdictParser
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private sealed record JudgePayload(string? Verdict, string? Reason);

    /// <summary>解析成功返回（结论，理由）；不可解析返回 null</summary>
    public static JudgeOutcome? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var json = ExtractJson(text);
        if (json is null) return null;

        JudgePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<JudgePayload>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }

        if (payload?.Verdict is null) return null;

        // verdict 白名单：大小写归一后必须是 pass / fail，其他一律整体拒绝
        var verdict = payload.Verdict.Trim().ToLowerInvariant();
        return verdict switch
        {
            "pass" => new JudgeOutcome(AnswerVerdict.Pass, ReasonOrNull(payload.Reason)),
            "fail" => new JudgeOutcome(AnswerVerdict.Fail, ReasonOrNull(payload.Reason)),
            _ => null
        };
    }

    /// <summary>
    /// 从模型输出里抠出 JSON 对象：剥 ``` 围栏、忽略前后闲话，
    /// 取第一个 { 到最后一个 } 之间的内容。抠不出来返回 null。
    /// </summary>
    internal static string? ExtractJson(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        return text[start..(end + 1)];
    }

    private static string? ReasonOrNull(string? reason)
    {
        var trimmed = reason?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

/// <summary>
/// LLM 回答层裁判。一次很小的模型调用：温度 0、输出上限很低、超时很短——
/// 与 QueryRewriter 同一套小调用纪律。判分失败一律返回 Error，不抛、不猜。
/// </summary>
public sealed class LlmAnswerJudge(IChatClient chatClient, ILogger<LlmAnswerJudge> logger) : IAnswerJudge
{
    public const int TimeoutSeconds = 15;
    public const int MaxOutputTokens = 200;

    public static readonly string Prompt = """
        你是企业知识库问答的质量裁判。给你【用户问题】【期望要点】【待评判答案】，
        判断答案是否正确回答了问题、是否覆盖全部期望要点。
        判定标准：
        1. 期望要点全部出现且没有事实错误 → pass；
        2. 缺少任一要点、答非所问或与要点矛盾 → fail；
        3. 只评判内容本身，不评价文风、长度和引用标注。
        只输出一个 JSON 对象，格式：{"verdict":"pass 或 fail","reason":"一句话理由"}
        不要输出其他任何内容。
        """;

    public async Task<JudgeOutcome> JudgeAsync(
        string question, IReadOnlyList<string> keywords, string answer, CancellationToken ct = default)
    {
        var expected = keywords.Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, Prompt),
            new(ChatRole.User, $"""
                【用户问题】
                {question}

                【期望要点】
                {(expected.Count > 0 ? string.Join("；", expected) : "（无——按答案是否合理回答了问题判定）")}

                【待评判答案】
                {answer}
                """)
        };

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            using var costScope = CostContext.Override(category: CostCategory.EvalJudge);

            var response = await chatClient.GetResponseAsync(messages, new ChatOptions
            {
                Temperature = 0f,
                MaxOutputTokens = MaxOutputTokens
            }, cts.Token);

            var outcome = JudgeVerdictParser.Parse(response.Text);
            if (outcome is not null) return outcome;

            // fail-closed：裁判说了废话，这次判分作废，记 Error 而不是猜一个
            logger.LogWarning("裁判输出不可解析，判分记 Error：{Output}",
                response.Text is { Length: > 200 } t ? t[..200] : response.Text);
            return new JudgeOutcome(AnswerVerdict.Error, "裁判输出不可解析");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 评测被取消，交给上层终止
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "裁判调用失败，判分记 Error");
            return new JudgeOutcome(AnswerVerdict.Error, "裁判调用失败");
        }
    }
}
