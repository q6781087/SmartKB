using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>
/// 文档处理队列的持久化实现。
/// Database 模式的认领依赖 PostgreSQL 的 FOR UPDATE SKIP LOCKED：
/// 认领与状态推进（Uploaded → Parsing）在同一条 UPDATE 内完成，多实例不会重复消费。
/// </summary>
public sealed class DocumentQueueStore(SmartKbDbContext db) : StoreBase(db), IDocumentQueueStore
{
    public bool IsRelational => Db.Database.IsRelational();

    public Task<List<long>> ListPendingIdsAsync(CancellationToken ct = default) =>
        Db.Documents.AsNoTracking()
            .Where(d => d.Status == DocumentStatus.Uploaded || d.Status == DocumentStatus.Parsing)
            .Select(d => d.Id)
            .ToListAsync(ct);

    public async Task<long?> ClaimNextAsync(string owner, int leaseSeconds, CancellationToken ct = default)
    {
        var result = await ExecuteAsync(QueueSql.ClaimNext, scalar: true, ct,
            ("@owner", owner), ("@leaseSeconds", leaseSeconds));
        return result is long id ? id : result is int i ? i : null;
    }

    public async Task<int> RecoverStaleParsingAsync(CancellationToken ct = default) =>
        (int)(await ExecuteAsync(QueueSql.RecoverStaleParsing, scalar: false, ct))!;

    public async Task<bool> RenewLeaseAsync(
        long documentId, string owner, int leaseSeconds, CancellationToken ct = default) =>
        (int)(await ExecuteAsync(QueueSql.RenewLease, scalar: false, ct,
            ("@id", documentId), ("@owner", owner), ("@leaseSeconds", leaseSeconds)))! > 0;

    public async Task<bool> ReleaseLeaseAsync(
        long documentId, string owner, CancellationToken ct = default) =>
        (int)(await ExecuteAsync(QueueSql.ReleaseLease, scalar: false, ct,
            ("@id", documentId), ("@owner", owner)))! > 0;

    private async Task<object?> ExecuteAsync(
        string sql, bool scalar, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        var conn = Db.Database.GetDbConnection();
        var closeAfter = conn.State != System.Data.ConnectionState.Open;
        if (closeAfter) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value;
                cmd.Parameters.Add(p);
            }
            return scalar
                ? await cmd.ExecuteScalarAsync(ct)
                : await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (closeAfter) await conn.CloseAsync();
        }
    }
}

/// <summary>
/// 文档入库流水线的持久化实现。
/// 分块与台账行的写入只挂起变更，提交时机由调用方按批控制——
/// 与改造前"逐批 db.SaveChangesAsync"的事务边界完全一致。
/// </summary>
public sealed class IngestionStore(SmartKbDbContext db) : StoreBase(db), IIngestionStore
{
    public Task<KbDocument?> FindWithKnowledgeBaseAsync(
        long documentId, CancellationToken ct = default) =>
        Db.Documents.Include(d => d.KnowledgeBase)
            .FirstOrDefaultAsync(d => d.Id == documentId, ct);

    public async Task PurgeDerivedAsync(long documentId, CancellationToken ct = default)
    {
        // 关系型：单条 DELETE 批量清理；InMemory 不支持 ExecuteDelete，走逐条移除
        if (Db.Database.IsRelational())
        {
            await Db.Chunks.Where(c => c.DocumentId == documentId).ExecuteDeleteAsync(ct);
            await Db.LedgerRows.Where(r => r.SourceDocumentId == documentId).ExecuteDeleteAsync(ct);
            return;
        }

        Db.Chunks.RemoveRange(await Db.Chunks.Where(c => c.DocumentId == documentId).ToListAsync(ct));
        Db.LedgerRows.RemoveRange(
            await Db.LedgerRows.Where(r => r.SourceDocumentId == documentId).ToListAsync(ct));
        await Db.SaveChangesAsync(ct);
    }

    public void AddChunks(IEnumerable<KbChunk> chunks) => Db.Chunks.AddRange(chunks);

    public void AddLedgerRows(IEnumerable<KbLedgerRow> rows) => Db.LedgerRows.AddRange(rows);

    public async Task<bool> RemoveReplacedDocumentAsync(long documentId, CancellationToken ct = default)
    {
        var doc = await Db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null) return false;

        // 数据清理顺序与 DocumentService.DeleteAsync 一致：派生数据 → 授权 → 记录
        await PurgeDerivedAsync(documentId, ct);
        var grants = await Db.DocumentGrants.Where(g => g.DocumentId == documentId).ToListAsync(ct);
        Db.DocumentGrants.RemoveRange(grants);
        Db.Documents.Remove(doc);
        await Db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> RestoreReplacedDocumentAsync(long documentId, CancellationToken ct = default)
    {
        // 非关系型（单测）不支持 ExecuteUpdate，走逐条
        if (!Db.Database.IsRelational())
        {
            var doc = await Db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, ct);
            if (doc is null || doc.Status != DocumentStatus.Disabled) return false;
            doc.Status = DocumentStatus.Indexed;
            await Db.SaveChangesAsync(ct);
            return true;
        }

        var affected = await Db.Documents
            .Where(d => d.Id == documentId && d.Status == DocumentStatus.Disabled)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DocumentStatus.Indexed), ct);
        return affected > 0;
    }
}
