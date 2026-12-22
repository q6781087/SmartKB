using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

/// <summary>
/// 文档处理队列的持久化端口。
///
/// 队列有两种运行模式（见 QueueMode）：
/// - Memory：进程内 Channel，启动时靠 <see cref="ListPendingIdsAsync"/> 做自恢复；
/// - Database：多实例，靠 <see cref="ClaimNextAsync"/> 的原子认领抢占，天然不重复消费。
///
/// 认领依赖 PostgreSQL 的 FOR UPDATE SKIP LOCKED，因此 <see cref="IsRelational"/> 为 false
/// （单测用的 InMemory）时调用方应退回 Memory 模式语义，不进入 Database 消费循环。
/// </summary>
public interface IDocumentQueueStore : IStore
{
    /// <summary>是否关系型提供程序（决定是否具备 SKIP LOCKED 原子认领能力）</summary>
    bool IsRelational { get; }

    /// <summary>启动恢复：Uploaded 与 Parsing 状态的文档 Id（按 Id 升序）</summary>
    Task<List<long>> ListPendingIdsAsync(CancellationToken ct = default);

    /// <summary>
    /// 认领下一条待处理文档：把 Id 最小的 Uploaded 文档置为 Parsing 并返回其 Id，
    /// 认领与状态推进在同一条 UPDATE 内完成。没有待处理文档时返回 null。
    /// </summary>
    Task<long?> ClaimNextAsync(CancellationToken ct = default);

    /// <summary>崩溃恢复：把停留在 Parsing 的遗留文档放回 Uploaded，返回影响行数</summary>
    Task<int> RecoverStaleParsingAsync(CancellationToken ct = default);
}

/// <summary>
/// 文档入库流水线的持久化端口（解析 → 切分 → 向量化 → 入库）。
///
/// 分批写入的边界由调用方控制：<see cref="AddChunks"/> 只挂起变更，
/// 每批由调用方 <see cref="IStore.SaveChangesAsync"/> 提交，与改造前逐批 db.SaveChangesAsync 一致。
/// </summary>
public interface IIngestionStore : IStore
{
    /// <summary>
    /// 按主键取文档并加载所属知识库（跟踪实体）。
    /// 状态流转与台账开关判断都依赖该实体，因此必须保持跟踪状态。
    /// </summary>
    Task<KbDocument?> FindWithKnowledgeBaseAsync(long documentId, CancellationToken ct = default);

    /// <summary>
    /// 清理该文档派生的旧分块与台账行（重试场景）。
    /// 关系型走单条 DELETE；否则逐条移除并提交（InMemory 不支持 ExecuteDelete）。
    /// </summary>
    Task PurgeDerivedAsync(long documentId, CancellationToken ct = default);

    /// <summary>追加分块（不提交）</summary>
    void AddChunks(IEnumerable<KbChunk> chunks);

    /// <summary>追加台账行（不提交）</summary>
    void AddLedgerRows(IEnumerable<KbLedgerRow> rows);
}
