using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

/// <summary>
/// 嵌入模型重建的持久化端口。
/// 承载"暂存向量 → 跨实例原子激活"的全部数据操作，包含 PostgreSQL 专有的
/// advisory lock、批量删除与向量回写；非 PostgreSQL 环境下退化为逐条 Delete 语义。
/// </summary>
public interface IEmbeddingRebuildStore : IStore
{
    /// <summary>最新一条重建任务（按创建时间倒序）</summary>
    Task<EmbeddingRebuildJob?> GetLatestJobAsync(CancellationToken ct = default);

    /// <summary>按主键重读任务（失败路径先清空跟踪器再重读，拿到干净实体）</summary>
    Task<EmbeddingRebuildJob> GetJobAsync(Guid id, CancellationToken ct = default);

    /// <summary>待执行的任务（queued / running，按创建时间升序）</summary>
    Task<EmbeddingRebuildJob?> GetNextClaimableJobAsync(CancellationToken ct = default);

    void AddJob(EmbeddingRebuildJob job);

    Task<int> CountChunksAsync(CancellationToken ct = default);

    Task<bool> HasChunksAsync(CancellationToken ct = default);

    Task<int> CountVectorsAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>尚未生成暂存向量的分块，按 Id 升序取最多 take 条</summary>
    Task<List<ChunkTextRow>> ListMissingChunksAsync(
        Guid jobId, int take, CancellationToken ct = default);

    /// <summary>按分块 Id 取当前正文（用于写入暂存向量前核对分块是否已被删除或重生成）</summary>
    Task<Dictionary<long, string>> GetChunkContentsAsync(
        IReadOnlyCollection<long> chunkIds, CancellationToken ct = default);

    /// <summary>写入暂存向量（向量类型在数据层构造）</summary>
    void AddVectors(Guid jobId, IReadOnlyList<PendingVector> vectors);

    /// <summary>把暂存向量实体从变更跟踪器摘除（长任务避免跟踪器膨胀）</summary>
    void DetachVectors();

    /// <summary>清理已放弃/已完成任务遗留的暂存向量</summary>
    Task DeleteObsoleteVectorsAsync(CancellationToken ct = default);

    /// <summary>删除某任务的暂存向量</summary>
    Task DeleteVectorsAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>把暂存向量一次性回写到 kb_chunks（仅 PostgreSQL；其他提供程序为空操作）</summary>
    Task ActivateVectorsAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>
    /// 尝试获取工作者选主锁（pg_try_advisory_lock）。
    /// 返回 null 表示未抢到锁，应放弃本轮；非 PostgreSQL 环境返回空操作句柄。
    /// </summary>
    Task<IAsyncDisposable?> TryAcquireWorkerLockAsync(CancellationToken ct = default);
}
