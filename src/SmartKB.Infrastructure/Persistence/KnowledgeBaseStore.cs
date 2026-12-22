using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>知识库的 EF Core 实现</summary>
public sealed class KnowledgeBaseStore(SmartKbDbContext db) : StoreBase(db), IKnowledgeBaseStore
{
    public Task<List<KnowledgeBaseListRow>> ListAsync(
        long userId, IReadOnlyCollection<long> roleIds, bool isAdmin, CancellationToken ct = default)
    {
        var query = Db.KnowledgeBases.AsNoTracking();
        if (!isAdmin)
        {
            // 非管理员只看到被授权的库（用户直授权或角色授权）
            query = query.Where(kb => Db.Permissions.Any(p =>
                p.KbId == kb.Id &&
                (p.UserId == userId || (p.RoleId != null && roleIds.Contains(p.RoleId.Value)))));
        }

        return query
            .Select(kb => new KnowledgeBaseListRow(kb, Db.Documents.Count(d => d.KbId == kb.Id)))
            .ToListAsync(ct);
    }

    public Task<List<KnowledgeBaseBrief>> ListBriefAsync(
        IReadOnlyCollection<long>? scope, CancellationToken ct = default)
    {
        var query = Db.KnowledgeBases.AsNoTracking();
        if (scope is not null)
            query = query.Where(k => scope.Contains(k.Id));

        return query.OrderBy(k => k.Id)
            .Select(k => new KnowledgeBaseBrief(k.Id, k.Name))
            .ToListAsync(ct);
    }

    public async Task<KnowledgeBase?> FindAsync(long id, CancellationToken ct = default) =>
        await Db.KnowledgeBases.FindAsync([id], ct);

    public Task<int> CountDocumentsAsync(long kbId, CancellationToken ct = default) =>
        Db.Documents.CountAsync(d => d.KbId == kbId, ct);

    public async Task<ITransactionScope?> BeginWriteAsync(long kbId, CancellationToken ct = default)
    {
        var tx = await BeginTransactionAsync(ct);
        if (tx is null) return null;
        try
        {
            // 等待同库写入提交后再查授权和文档。不存在的库留给应用层在鉴权后处理。
            await Db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM kb_knowledge_bases WHERE \"Id\" = {kbId} FOR UPDATE", ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    public Task<bool> ExistsAsync(long id, CancellationToken ct = default) =>
        Db.KnowledgeBases.AsNoTracking().AnyAsync(k => k.Id == id, ct);

    public Task<bool> AnyByNameAsync(string name, CancellationToken ct = default) =>
        Db.KnowledgeBases.AnyAsync(kb => kb.Name == name, ct);

    public void Add(KnowledgeBase kb) => Db.KnowledgeBases.Add(kb);

    public void Remove(KnowledgeBase kb) => Db.KnowledgeBases.Remove(kb);
}

/// <summary>文档与文档级授权的 EF Core 实现</summary>
public sealed class DocumentStore(SmartKbDbContext db) : StoreBase(db), IDocumentStore
{
    public Task<List<DocumentListRow>> ListAsync(
        long kbId, long userId, IReadOnlyCollection<long> roleIds, bool canManage,
        CancellationToken ct = default)
    {
        var query = Db.Documents.AsNoTracking().Where(d => d.KbId == kbId);

        // 文档级授权：Manage 权限/管理员看全量；只读用户看不到"被设了白名单且不含自己"的文档
        if (!canManage)
        {
            query = query.Where(d =>
                !Db.DocumentGrants.Any(g => g.DocumentId == d.Id) ||
                Db.DocumentGrants.Any(g => g.DocumentId == d.Id &&
                    (g.UserId == userId ||
                     (g.RoleId != null && roleIds.Contains(g.RoleId.Value)))));
        }

        return query
            .Select(d => new DocumentListRow(d, Db.Chunks.Count(c => c.DocumentId == d.Id)))
            .ToListAsync(ct);
    }

    public Task<KbDocument?> FindOwnedAsync(
        long kbId, long documentId, CancellationToken ct = default) =>
        Db.Documents.FirstOrDefaultAsync(d => d.Id == documentId && d.KbId == kbId, ct);

    public Task<List<KbDocument>> ListIndexedByNameAsync(
        long kbId, string fileName, CancellationToken ct = default) =>
        Db.Documents
            .Where(d => d.KbId == kbId
                && d.Status == DocumentStatus.Indexed
                && d.FileName.ToLower() == fileName.ToLower())
            .OrderByDescending(d => d.IndexedAt)
            .ToListAsync(ct);

    public void Add(KbDocument document) => Db.Documents.Add(document);

    public void Remove(KbDocument document) => Db.Documents.Remove(document);

    public async Task DeleteRelatedAsync(long documentId, CancellationToken ct = default)
    {
        // 清理向量、台账与文档级授权数据
        await Db.Chunks.Where(c => c.DocumentId == documentId).ExecuteDeleteAsync(ct);
        await Db.LedgerRows.Where(r => r.SourceDocumentId == documentId).ExecuteDeleteAsync(ct);
        await Db.DocumentGrants.Where(g => g.DocumentId == documentId).ExecuteDeleteAsync(ct);
    }

    public Task<List<KbDocumentGrant>> ListGrantsAsync(
        long documentId, bool tracking = false, CancellationToken ct = default)
    {
        var query = tracking ? Db.DocumentGrants : Db.DocumentGrants.AsNoTracking();
        return query.Where(g => g.DocumentId == documentId).ToListAsync(ct);
    }

    public void AddGrants(IEnumerable<KbDocumentGrant> grants) => Db.DocumentGrants.AddRange(grants);

    public void RemoveGrants(IEnumerable<KbDocumentGrant> grants) => Db.DocumentGrants.RemoveRange(grants);
}

/// <summary>知识库授权的 EF Core 实现</summary>
public sealed class PermissionStore(SmartKbDbContext db) : StoreBase(db), IPermissionStore
{
    public Task<bool> AnyAsync(
        long kbId, long? userId, long? roleId, CancellationToken ct = default) =>
        Db.Permissions.AnyAsync(p =>
            p.KbId == kbId && p.UserId == userId && p.RoleId == roleId, ct);

    public Task<bool> AnyGrantAsync(
        long kbId, long userId, IReadOnlyCollection<long> roleIds, bool requireManage,
        CancellationToken ct = default)
    {
        var query = Db.Permissions.AsNoTracking().Where(p =>
            p.KbId == kbId &&
            (p.UserId == userId || (p.RoleId != null && roleIds.Contains(p.RoleId.Value))));

        if (requireManage)
            query = query.Where(p => p.Level == PermissionLevel.Manage);

        return query.AnyAsync(ct);
    }

    public Task<List<KbPermission>> ListByKbAsync(long kbId, CancellationToken ct = default) =>
        Db.Permissions.AsNoTracking()
            .Where(p => p.KbId == kbId)
            .Include(p => p.User)
            .Include(p => p.Role)
            .ToListAsync(ct);

    public async Task<List<long>> ListAccessibleKbIdsAsync(
        long userId, IReadOnlyCollection<long> roleIds, CancellationToken ct = default) =>
        await Db.Permissions.AsNoTracking()
            .Where(p => p.UserId == userId ||
                        (p.RoleId != null && roleIds.Contains(p.RoleId.Value)))
            .Select(p => p.KbId)
            .Distinct()
            .ToListAsync(ct);

    public Task<long?> FindKbIdAsync(long id, CancellationToken ct = default) =>
        Db.Permissions.Where(p => p.Id == id).Select(p => (long?)p.KbId).SingleOrDefaultAsync(ct);

    public Task<KbPermission?> FindOwnedAsync(long kbId, long id, CancellationToken ct = default) =>
        Db.Permissions.SingleOrDefaultAsync(p => p.KbId == kbId && p.Id == id, ct);

    public void Add(KbPermission permission) => Db.Permissions.Add(permission);

    public void Remove(KbPermission permission) => Db.Permissions.Remove(permission);
}
