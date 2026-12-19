using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

public sealed class EvalStore(SmartKbDbContext db) : StoreBase(db), IEvalStore
{
    public Task<List<EvalCase>> ListCasesAsync(long? kbId, List<long>? caseIds, CancellationToken ct)
    {
        var query = Db.EvalCases.AsNoTracking();
        if (kbId.HasValue) query = query.Where(c => c.KnowledgeBaseId == kbId.Value);
        if (caseIds is not null) query = query.Where(c => caseIds.Contains(c.Id));
        return query.OrderBy(c => c.Id).ToListAsync(ct);
    }

    public ValueTask<EvalCase?> FindCaseAsync(long id, CancellationToken ct) =>
        Db.EvalCases.FindAsync([id], ct);

    public void AddCase(EvalCase item) => Db.EvalCases.Add(item);
    public void RemoveCase(EvalCase item) => Db.EvalCases.Remove(item);
    public void AddRun(EvalRun run) => Db.EvalRuns.Add(run);

    public async Task<(int Total, List<EvalRun> Items)> ListRunsAsync(int skip, int take, CancellationToken ct)
    {
        var total = await Db.EvalRuns.CountAsync(ct);
        var items = await Db.EvalRuns.AsNoTracking().OrderByDescending(r => r.Id)
            .Skip(skip).Take(take).ToListAsync(ct);
        return (total, items);
    }

    public void AddAnswerRun(EvalAnswerRun run) => Db.EvalAnswerRuns.Add(run);

    public async Task<(int Total, List<EvalAnswerRun> Items)> ListAnswerRunsAsync(int skip, int take, CancellationToken ct)
    {
        var total = await Db.EvalAnswerRuns.CountAsync(ct);
        var items = await Db.EvalAnswerRuns.AsNoTracking().OrderByDescending(r => r.Id)
            .Skip(skip).Take(take).ToListAsync(ct);
        return (total, items);
    }
}
