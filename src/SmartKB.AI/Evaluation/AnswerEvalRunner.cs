using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Evaluation;
using SmartKB.AI.Agent;
using SmartKB.AI.Cost;
using SmartKB.AI.Retrieval;
using SmartKB.Abstractions.Domain.Entities;

// Microsoft.Extensions.AI 与 Abstractions.Domain.Entities 都有 ChatMessage，评测运行器两个命名空间都要用
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SmartKB.AI.Evaluation;

/// <summary>
/// 回答层评测运行器：固定证据生成答案，两层判分（关键词确定性判定 + LLM 裁判）。
///
/// 与线上问答的差异（口径，必须知道评测测的是什么）：
/// - 证据固定：每题按当前 TopK 检索一次，把片段原文直接拼进 prompt，
///   模型不再自己调工具——「检索找没找到」由检索层指标管，这里只管「给定证据答得对不对」；
/// - 不带追问改写与多轮历史：评测题都是独立问题；
/// - 温度 0：评测要可复现，线上创意性温度不进评测。
///
/// 单题失败（检索失败 / 生成失败 / 裁判失败）计 Error 不中断整轮——
/// 评测跑批一次要花不少钱，一条坏用例就废掉整轮，谁也负担不起。
/// </summary>
public class AnswerEvalRunner(
    IKnowledgeRetrievalService retrieval,
    IChatClient chatClient,
    IAnswerJudge judge,
    IRagSettingsProvider settingsProvider,
    ILogger<AnswerEvalRunner> logger) : IAnswerEvalRunner
{
    public const int AnswerTimeoutSeconds = 60;
    public const int AnswerMaxOutputTokens = 1024;

    public async Task<EvalAnswerRun> RunAsync(
        IReadOnlyList<EvalCase> cases, string triggeredBy, CancellationToken ct = default)
    {
        var settings = await settingsProvider.GetAsync(ct);
        var topK = settings.TopK;
        var systemPrompt = settings.SystemPrompt;

        var started = DateTime.UtcNow;
        var results = new List<AnswerCaseResult>();

        foreach (var c in cases)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await EvaluateCaseAsync(c, topK, systemPrompt, ct));
        }

        var errors = results.Count(r => r.Verdict == AnswerVerdict.Error);
        // 关键词是确定性判定：答案都没生成出来就是没通过，分母是全部用例；
        // 裁判通过率的分母只算有效判定——Error 不算答错也不算答对，混进分母就是在骗人。
        // 全部用例都 Error 时记 0，同时 JudgeErrorCount = CaseCount 一眼可见这轮作废
        var keywordPass = results.Count(r => r.KeywordPass);
        var answerPass = results.Count(r => r.Verdict == AnswerVerdict.Pass);
        var valid = results.Count - errors;

        return new EvalAnswerRun
        {
            TopK = topK,
            CaseCount = results.Count,
            KeywordPassRate = results.Count > 0 ? (double)keywordPass / results.Count : 0,
            AnswerPassRate = valid > 0 ? (double)answerPass / valid : 0,
            JudgeErrorCount = errors,
            Model = ResolveModelName(),
            DurationMs = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            DetailsJson = System.Text.Json.JsonSerializer.Serialize(results),
            TriggeredBy = triggeredBy,
            CreatedAt = DateTime.UtcNow,
        };
    }

    private async Task<AnswerCaseResult> EvaluateCaseAsync(
        EvalCase c, int topK, string systemPrompt, CancellationToken ct)
    {
        List<RetrievedChunk> chunks;
        try
        {
            // 检索口径与检索层评测一致：单库、无过滤、caller=null（管理员视角）
            chunks = await retrieval.SearchAsync(c.Question, [c.KnowledgeBaseId], topK, null, null, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "回答层评测用例 {CaseId} 检索失败，记 Error", c.Id);
            return new AnswerCaseResult(c.Id, c.Question, null, [], ParseKeywords(c), false,
                AnswerVerdict.Error, null, "检索失败");
        }

        var expected = ParseKeywords(c);

        string? answer = null;
        string? error = null;
        try
        {
            answer = await GenerateAnswerAsync(c.Question, chunks, systemPrompt, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "回答层评测用例 {CaseId} 答案生成失败，记 Error", c.Id);
            error = "答案生成失败";
        }

        // 关键词判定与裁判判定独立进行：裁判挂了，关键词判定照样有效
        var (hits, missing) = KeywordJudge.Evaluate(answer, expected);

        if (error is not null)
            return new AnswerCaseResult(c.Id, c.Question, answer, hits, missing,
                KeywordJudge.IsPass(missing), AnswerVerdict.Error, null, error);

        var outcome = await judge.JudgeAsync(c.Question, expected, answer!, ct);
        return new AnswerCaseResult(c.Id, c.Question, answer, hits, missing,
            KeywordJudge.IsPass(missing), outcome.Verdict, outcome.Reason,
            outcome.Verdict == AnswerVerdict.Error ? outcome.Reason : null);
    }

    private async Task<string> GenerateAnswerAsync(
        string question, List<RetrievedChunk> chunks, string systemPrompt, CancellationToken ct)
    {
        // 证据编号：评测不向用户展示引用，但标注要求与线上一致——评测口径贴近线上才有意义
        var indexes = Enumerable.Range(1, chunks.Count).ToList();
        var messages = new List<AiChatMessage>
        {
            new(ChatRole.System, systemPrompt),
            new(ChatRole.User, $"[知识库检索结果]\n{EvidenceFormatter.FormatResults(chunks, indexes)}"),
            new(ChatRole.User, question),
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(AnswerTimeoutSeconds));
        using var costScope = CostContext.Override(category: CostCategory.EvalAnswer);

        var response = await chatClient.GetResponseAsync(messages, new ChatOptions
        {
            Temperature = 0f,
            MaxOutputTokens = AnswerMaxOutputTokens
        }, cts.Token);

        var text = response.Text;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("模型返回了空答案");

        return text;
    }

    private static List<string> ParseKeywords(EvalCase c)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(c.ExpectedKeywordsJson) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private string ResolveModelName()
    {
        // 被评模型名从 chatClient 链路拿不到稳定标识（可切换包装），按内层 GetService 尽力而为；
        // 拿不到就记 "unknown"——口径快照缺了模型名，指标就不能跨模型比较，宁可留空也不编
        try
        {
            var inner = chatClient.GetService(typeof(Microsoft.Extensions.AI.ChatClientMetadata))
                as Microsoft.Extensions.AI.ChatClientMetadata;
            return inner?.DefaultModelId ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }
}
