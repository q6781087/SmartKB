using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>调用级成本账本的 EF Core 实现</summary>
public sealed class CostStore(SmartKbDbContext db) : StoreBase(db), ICostStore
{
    public void Add(AiCostEntry entry) => Db.AiCostEntries.Add(entry);

    public Task<List<AiCostEntry>> ListSinceAsync(DateTime since, CancellationToken ct = default) =>
        Db.AiCostEntries.AsNoTracking()
            .Where(e => e.CreatedAt >= since)
            .OrderByDescending(e => e.Id)
            .ToListAsync(ct);

    public async Task<decimal> SumCostAsync(DateTime since, long? kbId, CancellationToken ct = default)
    {
        var query = Db.AiCostEntries.AsNoTracking()
            .Where(e => e.CreatedAt >= since && e.CostCny != null);

        // 知识库范围是逗号分隔的 Id 快照（或 "all"）。按库归集时只算范围包含该库的调用，
        // 按「参与范围」归集而非精确分摊（一次调用可能覆盖多个库）。
        if (kbId is { } id)
        {
            var token = id.ToString();
            query = query.Where(e =>
                e.KnowledgeBaseScope == "all" ||
                (e.KnowledgeBaseScope != null && (
                    e.KnowledgeBaseScope == token ||
                    e.KnowledgeBaseScope.StartsWith(token + ",") ||
                    e.KnowledgeBaseScope.Contains("," + token + ",") ||
                    e.KnowledgeBaseScope.EndsWith("," + token))));
        }

        var rows = await query.Select(e => e.CostCny!.Value).ToListAsync(ct);
        return rows.Sum();
    }
}
