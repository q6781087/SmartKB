using Microsoft.EntityFrameworkCore;

namespace SmartKB.Infrastructure;

/// <summary>
/// PostgreSQL 跨实例读写屏障：一次查询/入库持有共享锁，配置保存和向量切换持有独占锁。
/// 同一 DbContext 的连接保持打开；Dispose 后解锁。与工作者选主锁使用不同编号。
/// </summary>
public sealed class EmbeddingModelLock : IAsyncDisposable
{
    private const long LockId = 7364201024;
    private readonly SmartKbDbContext db;
    private readonly bool exclusive;
    private readonly bool relational;

    private EmbeddingModelLock(SmartKbDbContext db, bool exclusive)
    {
        this.db = db;
        this.exclusive = exclusive;
        relational = db.Database.IsNpgsql();
    }

    public static async Task<EmbeddingModelLock> AcquireAsync(
        SmartKbDbContext db, bool exclusive = false, CancellationToken ct = default)
    {
        var handle = new EmbeddingModelLock(db, exclusive);
        if (!handle.relational) return handle;
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var sql = exclusive ? $"SELECT pg_advisory_lock({LockId})" : $"SELECT pg_advisory_lock_shared({LockId})";
            await db.Database.ExecuteSqlRawAsync(sql, ct);
            return handle;
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!relational) return;
        try
        {
            var sql = exclusive ? $"SELECT pg_advisory_unlock({LockId})" : $"SELECT pg_advisory_unlock_shared({LockId})";
            await db.Database.ExecuteSqlRawAsync(sql, CancellationToken.None);
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
