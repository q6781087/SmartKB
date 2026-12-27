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
    /// 认领下一条待处理文档：把 Id 最小的 Uploaded 文档置为 Parsing、打上租约并返回其 Id，
    /// 认领与状态推进在同一条 UPDATE 内完成。没有待处理文档时返回 null。
    /// </summary>
    Task<long?> ClaimNextAsync(string owner, int leaseSeconds, CancellationToken ct = default);

    /// <summary>
    /// 崩溃恢复：只把租约已过期的 Parsing 文档放回 Uploaded，返回影响行数。
    /// 租约未过期的文档归其他存活实例所有，绝不能重置。
    /// </summary>
    Task<int> RecoverStaleParsingAsync(CancellationToken ct = default);

    /// <summary>
    /// 续租：仅当文档仍为 Parsing 且租约仍归 owner 时刷新到期时间。
    /// 返回 false 表示租约已丢失（被恢复或被其他实例接管），持有方须立即停止写入。
    /// </summary>
    Task<bool> RenewLeaseAsync(long documentId, string owner, int leaseSeconds, CancellationToken ct = default);

    /// <summary>释放租约（入库完成或失败收尾时调用），仅当租约仍归 owner 时清空</summary>
    Task<bool> ReleaseLeaseAsync(long documentId, string owner, CancellationToken ct = default);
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

    /// <summary>
    /// 同名替换收尾：新文档入库成功后删除被替换的旧文档（分块、台账、授权与记录一并清理）。
    /// 旧文档可能已被管理员手动删除，返回 false 表示无事可做，调用方照常收尾。
    /// </summary>
    Task<bool> RemoveReplacedDocumentAsync(long documentId, CancellationToken ct = default);

    /// <summary>
    /// 同名替换回滚：新文档入库失败时把旧版本从 Disabled 恢复为 Indexed。
    /// 仅当它仍处于 Disabled（替换时的过渡态）才恢复——管理员若已手动删除或改状态，尊重现状。
    /// </summary>
    Task<bool> RestoreReplacedDocumentAsync(long documentId, CancellationToken ct = default);
}
