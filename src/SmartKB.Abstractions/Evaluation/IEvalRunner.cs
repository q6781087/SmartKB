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
