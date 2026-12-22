using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

/// <summary>问答会话与消息的持久化端口</summary>
public interface IChatStore : IStore
{
    /// <summary>会话归属校验：会话不存在或不属于该用户时返回 null</summary>
    Task<ChatSession?> FindOwnedSessionAsync(long userId, long sessionId, CancellationToken ct = default);

    Task<List<ChatSession>> ListSessionsAsync(long userId, CancellationToken ct = default);

    Task<List<ChatMessage>> ListMessagesAsync(long sessionId, CancellationToken ct = default);

    /// <summary>最近 take 条消息，按 Id 倒序取、升序返回前由调用方重排</summary>
    Task<List<ChatMessage>> ListRecentMessagesAsync(
        long sessionId, int take, CancellationToken ct = default);

    void AddSession(ChatSession session);

    void RemoveSession(ChatSession session);

    void AddMessage(ChatMessage message);
}

/// <summary>运行时配置（sys_settings）与嵌入重建任务台账的持久化端口</summary>
public interface ISettingsStore : IStore
{
    /// <summary>全部 rag.* 与 llm.* 覆盖项（不跟踪）</summary>
    Task<List<SysSetting>> ListRuntimeSettingsAsync(CancellationToken ct = default);

    /// <summary>全部 rag.* 与 llm.* 覆盖项（跟踪实体，用于删除或改写）</summary>
    Task<List<SysSetting>> ListRuntimeSettingsForWriteAsync(CancellationToken ct = default);

    Task<SysSetting?> FindAsync(string key, CancellationToken ct = default);

    Task<bool> AnyAsync(string key, CancellationToken ct = default);

    /// <summary>取或新建配置行（不提交；由调用方统一 SaveChanges）</summary>
    Task<SysSetting> GetOrCreateAsync(string key, CancellationToken ct = default);

    void Add(SysSetting setting);

    void RemoveRange(IEnumerable<SysSetting> settings);
}

/// <summary>配置化 Agent 工具的持久化端口</summary>
public interface IAgentToolStore : IStore
{
    /// <summary>全部工具，按 SortOrder 升序</summary>
    Task<List<AgentTool>> ListAsync(CancellationToken ct = default);

    /// <summary>已启用工具，按 SortOrder 升序取前 max 条（问答时加载注册表快照用）</summary>
    Task<List<AgentTool>> ListEnabledAsync(int max, CancellationToken ct = default);

    /// <summary>全部授权记录（问答时按工具聚合成白名单规则）</summary>
    Task<List<AgentToolGrant>> ListAllGrantsAsync(CancellationToken ct = default);

    /// <summary>存在任意授权记录（即"受白名单限制"）的工具 Id 集合</summary>
    Task<List<long>> ListRestrictedToolIdsAsync(CancellationToken ct = default);

    Task<AgentTool?> FindAsync(long id, CancellationToken ct = default);

    Task<bool> AnyByNameAsync(string name, long? excludeId, CancellationToken ct = default);

    /// <summary>串行化全局启用配额写入，锁覆盖计数至提交。非关系型测试存储返回 null。</summary>
    Task<ITransactionScope?> BeginQuotaWriteAsync(CancellationToken ct = default);

    /// <summary>已启用工具数量（可排除指定 Id）</summary>
    Task<int> CountEnabledAsync(long? excludeId, CancellationToken ct = default);

    Task<bool> AnyGrantAsync(long toolId, CancellationToken ct = default);

    Task<List<AgentToolGrant>> ListGrantsAsync(
        long toolId, bool tracking = false, CancellationToken ct = default);

    void Add(AgentTool tool);

    void Remove(AgentTool tool);

    void AddGrants(IEnumerable<AgentToolGrant> grants);

    void RemoveGrants(IEnumerable<AgentToolGrant> grants);
}

/// <summary>操作审计与工具审批审计的持久化端口</summary>
public interface IAuditStore : IStore
{
    void AddAuditLog(SysAuditLog log);

    void AddApprovalLog(ToolApprovalLog log);

    Task<AuditLogPageResult> QueryAsync(AuditPageQuery filter, CancellationToken ct = default);

    Task<ApprovalLogPageResult> QueryApprovalsAsync(
        ApprovalPageQuery filter, CancellationToken ct = default);
}

/// <summary>AI 调用观测的持久化端口</summary>
public interface IAiUsageStore : IStore
{
    void Add(AiInvocationLog log);

    /// <summary>时间窗口内的汇总（聚合下推到 SQL）</summary>
    Task<AiUsageAggregate> GetSummaryAsync(DateTime since, CancellationToken ct = default);

    /// <summary>时间窗口内的聚合原始行（仅 4 个标量，按天分组在应用层完成）</summary>
    Task<List<AiUsagePoint>> ListPointsAsync(DateTime since, CancellationToken ct = default);

    /// <summary>最近调用明细（含用户导航，供展示显示名）</summary>
    Task<List<AiInvocationLog>> ListRecentAsync(int limit, CancellationToken ct = default);
}
