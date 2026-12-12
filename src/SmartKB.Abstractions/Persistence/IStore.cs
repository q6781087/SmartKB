namespace SmartKB.Abstractions.Persistence;

/// <summary>
/// 持久化端口基约：所有 Store 共享同一个请求作用域内的工作单元。
///
/// 设计约束（与改造前保持完全一致）：
/// - 同一作用域内所有 Store 复用同一个 DbContext，因此任一 Store 的 SaveChangesAsync
///   都会提交该作用域内的全部挂起变更——这正是改造前直接调用 db.SaveChangesAsync 的语义；
/// - 实体保持跟踪状态，服务层对实体属性的赋值仍由后续 SaveChangesAsync 落库；
/// - 事务、变更跟踪器清理与跨实例锁都通过本接口暴露，服务层不接触任何 EF Core 类型。
/// </summary>
public interface IStore
{
    /// <summary>提交当前工作单元的全部挂起变更</summary>
    Task<int> SaveChangesAsync(CancellationToken ct = default);

    /// <summary>清空变更跟踪器（长任务失败后重读实体前使用）</summary>
    void ClearChangeTracker();

    /// <summary>
    /// 开启事务；非关系型提供程序（单测用的 InMemory）不支持事务时返回 null，
    /// 调用方按"无事务"继续执行。
    /// </summary>
    Task<ITransactionScope?> BeginTransactionAsync(CancellationToken ct = default);

    /// <summary>
    /// 获取嵌入模型跨实例读写屏障：exclusive=true 为独占（配置保存/向量切换），
    /// false 为共享（查询/入库）。非 PostgreSQL 环境返回空操作句柄。
    /// </summary>
    Task<IAsyncDisposable> AcquireModelLockAsync(bool exclusive = false, CancellationToken ct = default);
}

/// <summary>事务作用域：提交、回滚由调用方显式控制，释放时不再隐式提交</summary>
public interface ITransactionScope : IAsyncDisposable
{
    Task CommitAsync(CancellationToken ct = default);

    Task RollbackAsync(CancellationToken ct = default);
}
