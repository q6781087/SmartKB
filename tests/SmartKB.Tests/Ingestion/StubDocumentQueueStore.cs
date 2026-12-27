using SmartKB.Abstractions.Persistence;

namespace SmartKB.Tests.Ingestion;

/// <summary>
/// InMemory 单测用的队列桩：不做真实租约 SQL，只把 IStore 成员委托给同一个 DbContext 的 Store。
/// 真实租约行为由 LeaseRecoveryTests 的 SQL 文本断言 + Host 周期恢复测试锁定。
/// </summary>
public class StubDocumentQueueStore(IIngestionStore inner) : IDocumentQueueStore
{
    public virtual bool IsRelational => false;

    public Task<List<long>> ListPendingIdsAsync(CancellationToken ct = default) =>
        Task.FromResult(new List<long>());

    public virtual Task<long?> ClaimNextAsync(string owner, int leaseSeconds, CancellationToken ct = default) =>
        Task.FromResult<long?>(null);

    public virtual Task<int> RecoverStaleParsingAsync(CancellationToken ct = default) => Task.FromResult(0);

    public Task<bool> RenewLeaseAsync(
        long documentId, string owner, int leaseSeconds, CancellationToken ct = default) =>
        Task.FromResult(true);

    public Task<bool> ReleaseLeaseAsync(
        long documentId, string owner, CancellationToken ct = default) => Task.FromResult(true);

    public Task<int> SaveChangesAsync(CancellationToken ct = default) => inner.SaveChangesAsync(ct);
    public void ClearChangeTracker() => inner.ClearChangeTracker();
    public Task<ITransactionScope?> BeginTransactionAsync(CancellationToken ct = default) =>
        inner.BeginTransactionAsync(ct);
    public Task<IAsyncDisposable> AcquireModelLockAsync(bool exclusive = false, CancellationToken ct = default) =>
        inner.AcquireModelLockAsync(exclusive, ct);
}
