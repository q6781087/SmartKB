using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

public interface IEvalStore : IStore
{
    Task<List<EvalCase>> ListCasesAsync(long? kbId, List<long>? caseIds, CancellationToken ct);
    ValueTask<EvalCase?> FindCaseAsync(long id, CancellationToken ct);
    void AddCase(EvalCase item);
    void RemoveCase(EvalCase item);
    void AddRun(EvalRun run);
    Task<(int Total, List<EvalRun> Items)> ListRunsAsync(int skip, int take, CancellationToken ct);
    void AddAnswerRun(EvalAnswerRun run);
    Task<(int Total, List<EvalAnswerRun> Items)> ListAnswerRunsAsync(int skip, int take, CancellationToken ct);
}
