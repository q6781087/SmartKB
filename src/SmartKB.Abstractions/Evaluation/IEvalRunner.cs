using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Evaluation;

/// <summary>在管理员已选定的评测用例上运行检索，返回待保存的评测结果。</summary>
public interface IEvalRunner
{
    Task<EvalRun> RunAsync(IReadOnlyList<EvalCase> cases, string triggeredBy, CancellationToken ct);
}

/// <summary>单个用例的评测结果</summary>
public record EvalCaseResult(
    long CaseId,
    string Question,
    bool Hit,
    int? FirstHitRank,
    long? HitDocId,
    IReadOnlyList<long> MissingDocIds,
    IReadOnlyList<long> RetrievedDocIds);

/// <summary>回答层判分结论。Error 是「判分本身没完成」，与 Fail（答得不对）严格分开</summary>
public enum AnswerVerdict
{
    /// <summary>裁判判定答案正确</summary>
    Pass,

    /// <summary>裁判判定答案不正确</summary>
    Fail,

    /// <summary>答案生成或判分失败——不计入通过率分母之外的"答错"，单独计数</summary>
    Error
}

/// <summary>单次裁判的结论</summary>
public record JudgeOutcome(AnswerVerdict Verdict, string? Reason);

/// <summary>
/// 回答层裁判：给定问题、期望要点与待评判答案，给出结论。
/// 裁判模型与被评模型是否同一个由部署决定，接口不感知——判分失败必须表现为
/// Error（fail-closed），绝不能静默当成 Pass 或 Fail。
/// </summary>
public interface IAnswerJudge
{
    Task<JudgeOutcome> JudgeAsync(
        string question, IReadOnlyList<string> keywords, string answer, CancellationToken ct = default);
}

/// <summary>单个用例的回答层评测结果</summary>
public record AnswerCaseResult(
    long CaseId,
    string Question,

    /// <summary>模型生成的答案（生成失败为 null）</summary>
    string? Answer,

    /// <summary>关键词判定：答案里出现的关键词 / 缺失的关键词（确定性判定，先于裁判模型）</summary>
    IReadOnlyList<string> KeywordHits,
    IReadOnlyList<string> MissingKeywords,

    /// <summary>关键词全部命中即通过（期望关键词为空时视为通过——没有标准就不扣分）</summary>
    bool KeywordPass,

    AnswerVerdict Verdict,
    string? JudgeReason,
    string? Error);

/// <summary>回答层评测运行器：固定证据生成答案，两层判分（关键词 + LLM 裁判）</summary>
public interface IAnswerEvalRunner
{
    Task<Domain.Entities.EvalAnswerRun> RunAsync(
        IReadOnlyList<Domain.Entities.EvalCase> cases, string triggeredBy, CancellationToken ct);
}
