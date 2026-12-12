using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>
/// Store 公共基类：把 IStore 的四项工作单元能力（提交、跟踪器清理、事务、模型锁）
/// 统一建立在同一个 scoped DbContext 上。
/// </summary>
public abstract class StoreBase(SmartKbDbContext db) : IStore
{
    protected SmartKbDbContext Db { get; } = db;

    public Task<int> SaveChangesAsync(CancellationToken ct = default) => Db.SaveChangesAsync(ct);

    public void ClearChangeTracker() => Db.ChangeTracker.Clear();

    public async Task<ITransactionScope?> BeginTransactionAsync(CancellationToken ct = default)
    {
        // InMemory（单测）不支持事务，调用方按无事务路径继续
        if (!Db.Database.IsRelational()) return null;
        return new TransactionScope(await Db.Database.BeginTransactionAsync(ct));
    }

    public async Task<IAsyncDisposable> AcquireModelLockAsync(
        bool exclusive = false, CancellationToken ct = default) =>
        await EmbeddingModelLock.AcquireAsync(Db, exclusive, ct);

    private sealed class TransactionScope(IDbContextTransaction transaction) : ITransactionScope
    {
        public Task CommitAsync(CancellationToken ct = default) => transaction.CommitAsync(ct);

        public Task RollbackAsync(CancellationToken ct = default) => transaction.RollbackAsync(ct);

        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }

    /// <summary>非 PostgreSQL 环境下的空操作句柄</summary>
    protected sealed class NoopHandle : IAsyncDisposable
    {
        public static readonly NoopHandle Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
