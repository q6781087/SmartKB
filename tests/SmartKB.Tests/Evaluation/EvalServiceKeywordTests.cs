using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Evaluation;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.AI.Evaluation;
using SmartKB.AI.Retrieval;
using SmartKB.AI.Tools;
using SmartKB.Abstractions.Domain.Entities;

// Microsoft.Extensions.AI 与 Abstractions.Domain.Entities 都有 ChatMessage，桩里两个命名空间都在用
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SmartKB.Tests.Evaluation;

/// <summary>
/// 关键词清洗与校验的入口守则：回答层评测会把关键词拼进裁判提示词，
/// 存储时不设防的列表迟早把判分调用变成事故；" 更换 " 带空格存进去则永远判不中。
/// </summary>
public class EvalKeywordValidationTests
{
    // 关键词自动 Trim 去空去重。
    [Fact]
    public async Task Keywords_TrimAndDeduplicateNonEmptyValues()
    {
        var store = new StubEvalStore();
        var service = CreateService(store);

        var id = await service.UpsertCaseAsync(new EvalCaseUpsertDto(
            null, 1, "问题", [11L], [" 更换周期 ", "润滑", "润滑", "", "  "], null), CancellationToken.None);

        var saved = store.SavedCase!;
        Assert.Equal(["更换周期", "润滑"], Deserialize(saved.ExpectedKeywordsJson));
    }

    // 关键词超上限，拒绝入库。
    [Fact]
    public async Task KeywordCount_RejectsExcessEntriesBeforeSaving()
    {
        var service = CreateService(new StubEvalStore());
        var keywords = Enumerable.Range(1, EvalService.MaxKeywords + 1).Select(i => $"关键词{i}").ToList();

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            service.UpsertCaseAsync(new EvalCaseUpsertDto(null, 1, "问题", [11L], keywords, null), CancellationToken.None));

        Assert.Contains("最多", ex.Message);
    }

    // 单个关键词超长，拒绝入库。
    [Fact]
    public async Task KeywordLength_RejectsOversizedEntriesBeforeSaving()
    {
        var service = CreateService(new StubEvalStore());
        var tooLong = new string('长', EvalService.MaxKeywordLength + 1);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            service.UpsertCaseAsync(new EvalCaseUpsertDto(null, 1, "问题", [11L], [tooLong], null), CancellationToken.None));

        Assert.Contains("超过", ex.Message);
    }

    // 拒绝非管理员发起的评测请求。
    [Fact]
    public async Task Evaluation_RejectsNonAdmins()
    {
        var service = CreateService(new StubEvalStore(), isAdmin: false);

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.UpsertCaseAsync(new EvalCaseUpsertDto(null, 1, "问题", [11L], [], null), CancellationToken.None));
    }

    private static EvalService CreateService(StubEvalStore store, bool isAdmin = true) => new(
        store,
        StubEvalRunner.Instance,
        StubAnswerRunner.Instance,
        new StubCurrentUser(isAdmin));

    private static List<string> Deserialize(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<List<string>>(json)!;

    private sealed class StubCurrentUser(bool isAdmin) : ICurrentUser
    {
        public long UserId => 1;
        public bool IsAdmin => isAdmin;
        public bool IsAuthenticated => true;
    }

    private sealed class StubEvalRunner : IEvalRunner
    {
        public static readonly StubEvalRunner Instance = new();
        public Task<EvalRun> RunAsync(IReadOnlyList<EvalCase> cases, string triggeredBy, CancellationToken ct) =>
            Task.FromResult(new EvalRun { TriggeredBy = triggeredBy });
    }

    private sealed class StubAnswerRunner : IAnswerEvalRunner
    {
        public static readonly StubAnswerRunner Instance = new();
        public Task<EvalAnswerRun> RunAsync(IReadOnlyList<EvalCase> cases, string triggeredBy, CancellationToken ct) =>
            Task.FromResult(new EvalAnswerRun { TriggeredBy = triggeredBy });
    }

    /// <summary>内存桩：只实现评测链路实际触达的成员；SaveChanges 后SavedCase 才可读</summary>
    private sealed class StubEvalStore : IEvalStore
    {
        public EvalCase? SavedCase { get; private set; }

        public Task<List<EvalCase>> ListCasesAsync(long? kbId, List<long>? caseIds, CancellationToken ct) => Task.FromResult(new List<EvalCase>());
        public ValueTask<EvalCase?> FindCaseAsync(long id, CancellationToken ct) => new((EvalCase?)null);
        public void AddCase(EvalCase item) => SavedCase = item;
        public void RemoveCase(EvalCase item) { }
        public void AddRun(EvalRun run) { }
        public Task<(int Total, List<EvalRun> Items)> ListRunsAsync(int skip, int take, CancellationToken ct) => Task.FromResult((0, new List<EvalRun>()));
        public void AddAnswerRun(EvalAnswerRun run) { }
        public Task<(int Total, List<EvalAnswerRun> Items)> ListAnswerRunsAsync(int skip, int take, CancellationToken ct) => Task.FromResult((0, new List<EvalAnswerRun>()));

        public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(1);
        public void ClearChangeTracker() { }
        public Task<ITransactionScope?> BeginTransactionAsync(CancellationToken ct = default) => Task.FromResult<ITransactionScope?>(null);
        public Task<IAsyncDisposable> AcquireModelLockAsync(bool exclusive = false, CancellationToken ct = default) =>
            Task.FromResult<IAsyncDisposable>(new NoOpLock());

        private sealed class NoOpLock : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// 回答层评测运行器的降级守则：单题失败记 Error 不中断整轮——
/// 评测一次要烧真金白银的模型调用，一条坏用例废掉整轮的事不能发生。
/// </summary>
public class AnswerEvalRunnerTests
{
    // 正常路径，关键词与裁判两层结论都落明细。
    [Fact]
    public async Task AnswerEvaluation_RecordsKeywordAndModelVerdicts()
    {
        var retrieval = RetrievalStub.Ok(("手册.md", "主轴承更换周期为 6 个月"));
        var judge = StubJudge.Pass;
        var runner = CreateRunner(retrieval, AnswerOf("更换周期是 6 个月"), judge);

        var run = await runner.RunAsync([Case(1, "更换周期多久", ["更换周期"])], "tester", TestContext.Current.CancellationToken);

        Assert.Equal(1, run.CaseCount);
        Assert.Equal(1.0, run.KeywordPassRate);
        Assert.Equal(1.0, run.AnswerPassRate);
        Assert.Equal(0, run.JudgeErrorCount);
        var detail = Deserialize(run.DetailsJson).Single();
        Assert.Equal("更换周期是 6 个月", detail.Answer);
        Assert.True(detail.KeywordPass);
        Assert.Equal(AnswerVerdict.Pass, detail.Verdict);
    }

    // 检索失败，每题记 Error，整轮照常汇总。
    [Fact]
    public async Task RetrievalFailure_RecordsPerQuestionErrorsAndCompletesRun()
    {
        // 检索桩对所有题都抛异常：两题各记一个 Error，跑批不中断、指标不炸
        var retrieval = new ThrowingRetrieval();
        var runner = CreateRunner(retrieval, AnswerOf("不会被调用"), StubJudge.Pass);

        var run = await runner.RunAsync([Case(1, "q1", ["k1"]), Case(2, "q2", [])], "tester", TestContext.Current.CancellationToken);

        Assert.Equal(2, run.CaseCount);
        Assert.Equal(2, run.JudgeErrorCount);
        var details = Deserialize(run.DetailsJson);
        Assert.All(details, d => Assert.Equal(AnswerVerdict.Error, d.Verdict));
        Assert.Equal("检索失败", details[0].Error);
    }

    // 裁判失败时保留关键词结果，记录 Error 且不计入答错数。
    [Fact]
    public async Task JudgeFailure_PreservesKeywordResultAndExcludesErrorFromFailures()
    {
        var retrieval = RetrievalStub.Ok(("手册.md", "内容"));
        var runner = CreateRunner(retrieval, AnswerOf("答案里有关键词"), StubJudge.Error);

        var run = await runner.RunAsync([Case(1, "q", ["关键词"])], "tester", TestContext.Current.CancellationToken);

        Assert.Equal(1, run.JudgeErrorCount);
        Assert.Equal(0.0, run.AnswerPassRate);   // 无有效判定
        Assert.Equal(1.0, run.KeywordPassRate);  // 关键词判定独立于裁判
        var detail = Deserialize(run.DetailsJson).Single();
        Assert.Equal(["关键词"], detail.KeywordHits);
        Assert.Equal(AnswerVerdict.Error, detail.Verdict);
    }

    // 答案生成失败时记录 Error，不判定为答错。
    [Fact]
    public async Task AnswerGenerationFailure_RecordsErrorInsteadOfFailedVerdict()
    {
        var retrieval = RetrievalStub.Ok(("手册.md", "内容"));
        var runner = CreateRunner(retrieval, ThrowOf("模型超时"), StubJudge.Pass);

        var run = await runner.RunAsync([Case(1, "q", [])], "tester", TestContext.Current.CancellationToken);

        Assert.Equal(1, run.JudgeErrorCount);
        Assert.Null(Deserialize(run.DetailsJson).Single().Answer);
    }

    // 空评测集，全部指标为 0，不是满分。
    [Fact]
    public async Task EmptyEvaluationSet_ReturnsZeroForAllMetrics()
    {
        var runner = CreateRunner(RetrievalStub.Ok(), AnswerOf("x"), StubJudge.Pass);

        var run = await runner.RunAsync([], "tester", TestContext.Current.CancellationToken);

        Assert.Equal(0, run.CaseCount);
        Assert.Equal(0.0, run.KeywordPassRate);
        Assert.Equal(0.0, run.AnswerPassRate);
    }

    // ---------- 辅助 ----------

    private static EvalCase Case(long id, string question, List<string> keywords) => new()
    {
        Id = id,
        KnowledgeBaseId = 1,
        Question = question,
        ExpectedDocIdsJson = "[11]",
        ExpectedKeywordsJson = System.Text.Json.JsonSerializer.Serialize(keywords),
    };

    private static AnswerEvalRunner CreateRunner(
        IKnowledgeRetrievalService retrieval,
        Func<IReadOnlyList<AiChatMessage>, string?> answerRespond,
        IAnswerJudge judge) => new(
            retrieval,
            new StubAnswerChatClient(answerRespond),
            judge,
            StaticRagSettingsProvider.Default,
            NullLogger<AnswerEvalRunner>.Instance);

    private static Func<IReadOnlyList<AiChatMessage>, string?> AnswerOf(string text) => _ => text;
    private static Func<IReadOnlyList<AiChatMessage>, string?> ThrowOf(string message) =>
        _ => throw new InvalidOperationException(message);

    private static List<AnswerCaseResult> Deserialize(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<List<AnswerCaseResult>>(json)!;

    private sealed class StubJudge : IAnswerJudge
    {
        public static readonly StubJudge Pass = new(AnswerVerdict.Pass, null);
        public static readonly StubJudge Error = new(AnswerVerdict.Error, "裁判调用失败");

        private StubJudge(AnswerVerdict verdict, string? reason) { _outcome = new JudgeOutcome(verdict, reason); }

        private readonly JudgeOutcome _outcome;
        public Task<JudgeOutcome> JudgeAsync(
            string question, IReadOnlyList<string> keywords, string answer, CancellationToken ct = default) =>
            Task.FromResult(_outcome);
    }

    private sealed class StubAnswerChatClient(Func<IReadOnlyList<AiChatMessage>, string?> respond) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<AiChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var text = respond(messages.ToList()) ?? string.Empty;
            return Task.FromResult(new ChatResponse(new AiChatMessage(ChatRole.Assistant, text)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<AiChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class RetrievalStub(string fileName, string content) : IKnowledgeRetrievalService
    {
        public static IKnowledgeRetrievalService Ok(params (string Name, string Content)[] chunks) =>
            chunks.Length == 0 ? new RetrievalStub("x.md", "y") : new RetrievalStub(chunks[0].Name, chunks[0].Content);

        public Task<List<RetrievedChunk>> SearchAsync(
            string question, List<long>? accessibleKbIds, int topK = 8, CancellationToken ct = default) =>
            Task.FromResult(new List<RetrievedChunk>
            {
                new(101, 11, fileName, 0, content, null, 0.9f)
            });

        public Task<List<RetrievedChunk>> SearchAsync(
            string question, List<long>? accessibleKbIds, int topK,
            IReadOnlyList<MetadataFilter>? filters, CancellationToken ct = default) =>
            SearchAsync(question, accessibleKbIds, topK, ct);

        public Task<List<RetrievedChunk>> SearchAsync(
            string question, List<long>? accessibleKbIds, int topK,
            IReadOnlyList<MetadataFilter>? filters, ToolCaller? caller, CancellationToken ct = default) =>
            SearchAsync(question, accessibleKbIds, topK, ct);

        public Task<List<FilterableField>> GetFilterableFieldsAsync(
            List<long>? accessibleKbIds, CancellationToken ct = default) => Task.FromResult(new List<FilterableField>());
    }

    private sealed class ThrowingRetrieval : IKnowledgeRetrievalService
    {
        public Task<List<RetrievedChunk>> SearchAsync(
            string question, List<long>? accessibleKbIds, int topK = 8, CancellationToken ct = default) =>
            throw new HttpRequestException("向量服务不可用");

        public Task<List<RetrievedChunk>> SearchAsync(
            string question, List<long>? accessibleKbIds, int topK,
            IReadOnlyList<MetadataFilter>? filters, CancellationToken ct = default) =>
            SearchAsync(question, accessibleKbIds, topK, ct);

        public Task<List<RetrievedChunk>> SearchAsync(
            string question, List<long>? accessibleKbIds, int topK,
            IReadOnlyList<MetadataFilter>? filters, ToolCaller? caller, CancellationToken ct = default) =>
            SearchAsync(question, accessibleKbIds, topK, ct);

        public Task<List<FilterableField>> GetFilterableFieldsAsync(
            List<long>? accessibleKbIds, CancellationToken ct = default) =>
            throw new HttpRequestException("向量服务不可用");
    }
}
