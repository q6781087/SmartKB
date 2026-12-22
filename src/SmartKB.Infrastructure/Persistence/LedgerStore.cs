using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>
/// Excel 台账的持久化实现。
/// SQL 由调用方的纯函数构造器给出（字段白名单 + 固定操作符 + 参数化），
/// 这里只负责执行——安全边界不因分层而下移。
/// </summary>
public sealed class LedgerStore(SmartKbDbContext db) : StoreBase(db), ILedgerStore
{
    public bool IsRelational => Db.Database.IsRelational();

    public async Task<List<string>> ListFieldNamesAsync(long kbId, CancellationToken ct = default)
    {
        // 在数据库端取该库全部行的键（不再只采样前 200 行）。
        // RowDataJson 是 text 列，先转 jsonb 再展开键；行由入库流水线写入，均为合法 JSON。
        var sql = "SELECT k AS \"Value\" FROM kb_ledger_rows, " +
                  "LATERAL jsonb_object_keys(\"RowDataJson\"::jsonb) AS k " +
                  "WHERE \"KbId\" = {0} GROUP BY k ORDER BY k";
        return await Db.Database.SqlQueryRaw<string>(sql, kbId).ToListAsync(ct);
    }

    public Task<List<string>> ListRowJsonsAsync(long kbId, CancellationToken ct = default) =>
        Db.LedgerRows.AsNoTracking()
            .Where(r => r.KbId == kbId)
            .Select(r => r.RowDataJson)
            .ToListAsync(ct);

    public Task<List<KbLedgerRow>> QueryRowsAsync(
        string sql, IReadOnlyList<object> parameters, CancellationToken ct = default) =>
        Db.LedgerRows
            .FromSqlRaw(sql, [.. parameters])
            .AsNoTracking()
            .ToListAsync(ct);

    public Task<LedgerAggregateRow> AggregateAsync(
        string sql, IReadOnlyList<object> parameters, CancellationToken ct = default) =>
        Db.Database
            .SqlQueryRaw<LedgerAggregateRow>(sql, [.. parameters])
            .SingleAsync(ct);

    public Task<bool> AnyDocumentGrantInKbAsync(long kbId, CancellationToken ct = default)
    {
        var kbDocIds = Db.Documents.AsNoTracking().Where(d => d.KbId == kbId).Select(d => d.Id);
        return Db.DocumentGrants.AsNoTracking()
            .AnyAsync(g => kbDocIds.Contains(g.DocumentId), ct);
    }
}
