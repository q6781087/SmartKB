using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Persistence;
using SmartKB.Domain.Entities;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>
/// 嵌入模型重建的 EF Core 实现。
/// 把 PostgreSQL 专有的 advisory lock、批量删除、向量回写与暂存核对全部收敛到数据层，
/// 应用层只保留任务状态机与批处理编排。
/// </summary>
public sealed class EmbeddingRebuildStore(SmartKbDbContext db) : StoreBase(db), IEmbeddingRebuildStore
{
    // 工作者选主锁编号 7364201025（与 EmbeddingModelLock 的读写屏障锁编号 7364201024 不同）。
    // 锁编号是编译期常量，直接内联进 SQL，避免参数化后触发函数重载推断差异
    private const string TryLockSql = "SELECT pg_try_advisory_lock(7364201025) AS \"Value\"";
    private const string UnlockSql = "SELECT pg_advisory_unlock(7364201025)";

    public Task<EmbeddingRebuildJob?> GetLatestJobAsync(CancellationToken ct = default) =>
        Db.EmbeddingRebuildJobs.OrderByDescending(j => j.CreatedAt).FirstOrDefaultAsync(ct);

    public Task<EmbeddingRebuildJob> GetJobAsync(Guid id, CancellationToken ct = default) =>
        Db.EmbeddingRebuildJobs.SingleAsync(j => j.Id == id, ct);

    public Task<EmbeddingRebuildJob?> GetNextClaimableJobAsync(CancellationToken ct = default) =>
        Db.EmbeddingRebuildJobs.OrderBy(j => j.CreatedAt)
            .FirstOrDefaultAsync(j => j.Status == "queued" || j.Status == "running", ct);

    public void AddJob(EmbeddingRebuildJob job) => Db.EmbeddingRebuildJobs.Add(job);

    public Task<int> CountChunksAsync(CancellationToken ct = default) => Db.Chunks.CountAsync(ct);

    public Task<bool> HasChunksAsync(CancellationToken ct = default) => Db.Chunks.AnyAsync(ct);

    public Task<int> CountVectorsAsync(Guid jobId, CancellationToken ct = default) =>
        Db.EmbeddingRebuildVectors.CountAsync(v => v.JobId == jobId, ct);

    public Task<List<ChunkTextRow>> ListMissingChunksAsync(
        Guid jobId, int take, CancellationToken ct = default) =>
        Db.Chunks.AsNoTracking()
            .Where(c => !Db.EmbeddingRebuildVectors.Any(v => v.JobId == jobId && v.ChunkId == c.Id))
            .OrderBy(c => c.Id)
            .Select(c => new ChunkTextRow(c.Id, c.Content))
            .Take(take)
            .ToListAsync(ct);

    public Task<Dictionary<long, string>> GetChunkContentsAsync(
        IReadOnlyCollection<long> chunkIds, CancellationToken ct = default) =>
        Db.Chunks.AsNoTracking()
            .Where(c => chunkIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Content })
            .ToDictionaryAsync(c => c.Id, c => c.Content, ct);

    public void AddVectors(Guid jobId, IReadOnlyList<PendingVector> vectors) =>
        Db.EmbeddingRebuildVectors.AddRange(vectors.Select(v => new EmbeddingRebuildVector
        {
            JobId = jobId,
            ChunkId = v.ChunkId,
            ContentHash = v.ContentHash,
            Embedding = new Pgvector.Vector(v.Embedding)
        }));

    public void DetachVectors()
    {
        // 长任务不让暂存向量一直留在 ChangeTracker
        foreach (var entry in Db.ChangeTracker.Entries<EmbeddingRebuildVector>().ToArray())
            entry.State = EntityState.Detached;
    }

    public async Task DeleteObsoleteVectorsAsync(CancellationToken ct = default)
    {
        // 放弃配置后不再保留可能很大的暂存向量；失败任务保留用于重试
        var obsolete = Db.EmbeddingRebuildVectors.Where(v => Db.EmbeddingRebuildJobs.Any(j =>
            j.Id == v.JobId && (j.Status == "cancelled" || j.Status == "completed")));

        if (Db.Database.IsNpgsql())
        {
            await obsolete.ExecuteDeleteAsync(ct);
            return;
        }

        Db.EmbeddingRebuildVectors.RemoveRange(await obsolete.ToListAsync(ct));
        await SaveChangesAsync(ct);
    }

    public async Task DeleteVectorsAsync(Guid jobId, CancellationToken ct = default)
    {
        var query = Db.EmbeddingRebuildVectors.Where(v => v.JobId == jobId);
        if (Db.Database.IsRelational())
        {
            await query.ExecuteDeleteAsync(ct);
            return;
        }

        Db.EmbeddingRebuildVectors.RemoveRange(await query.ToListAsync(ct));
        await SaveChangesAsync(ct);
    }

    public async Task ActivateVectorsAsync(Guid jobId, CancellationToken ct = default)
    {
        if (!Db.Database.IsNpgsql()) return;

        await Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE kb_chunks AS c SET "Embedding" = v."Embedding"
            FROM sys_embedding_rebuild_vectors AS v
            WHERE v."JobId" = {jobId} AND v."ChunkId" = c."Id"
            """, ct);
    }

    public async Task<IAsyncDisposable?> TryAcquireWorkerLockAsync(CancellationToken ct = default)
    {
        if (!Db.Database.IsNpgsql()) return NoopHandle.Instance;

        await Db.Database.OpenConnectionAsync(ct);
        bool owner;
        try
        {
            owner = await Db.Database.SqlQueryRaw<bool>(TryLockSql).SingleAsync(ct);
        }
        catch
        {
            await Db.Database.CloseConnectionAsync();
            throw;
        }

        if (owner) return new WorkerLockHandle(Db);

        // 未抢到锁：连接不再需要，交还连接池后由调用方放弃本轮
        await Db.Database.CloseConnectionAsync();
        return null;
    }

    private sealed class WorkerLockHandle(SmartKbDbContext db) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(UnlockSql, CancellationToken.None);
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
    }
}
