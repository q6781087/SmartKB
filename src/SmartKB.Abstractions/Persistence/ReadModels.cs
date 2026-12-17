using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

// 读模型：持久层投影的返回载体。放在契约层是为了让 Infrastructure 能在 SQL 里完成投影，
// 而无需反向依赖 Application 的 DTO。Application 负责把这些行映射成对外 DTO。

/// <summary>AI 观测按天聚合的原始行（聚合仍在应用层完成，与改造前一致）</summary>
public sealed record AiUsagePoint(DateTime CreatedAt, bool Success, long? TotalTokens, int TotalMs);

/// <summary>AI 观测汇总（由数据库聚合得出）</summary>
public sealed record AiUsageAggregate(
    int Total, int Success, int DistinctUsers,
    long? TotalTokens, long? InputTokens, long? OutputTokens,
    double? AvgFirstTokenMs, double? AvgTotalMs);

/// <summary>知识库列表行：实体 + 文档数（避免加载全部文档行）</summary>
public sealed record KnowledgeBaseListRow(KnowledgeBase Entity, int DocumentCount);

/// <summary>知识库简要信息（网关模型列表等只需 Id 与名称的场景）</summary>
public sealed record KnowledgeBaseBrief(long Id, string Name);

/// <summary>文档列表行：实体 + 分块数</summary>
public sealed record DocumentListRow(KbDocument Entity, int ChunkCount);

/// <summary>重建任务待处理分块（仅取 Id 与正文，不加载向量）</summary>
public sealed record ChunkTextRow(long Id, string Content);

/// <summary>待写入的暂存向量：向量类型在数据层构造，应用层只传原始浮点数组</summary>
public sealed record PendingVector(long ChunkId, string ContentHash, float[] Embedding);

/// <summary>检索命中的分块内容（含所属文件名，供引用溯源）</summary>
public sealed record ChunkContentRow(
    long Id, long DocumentId, int Seq, string Content, string MetadataJson, string FileName);

/// <summary>文档 Id 与其元数据 JSON（元数据过滤的粗筛结果）</summary>
public sealed record DocumentMetaRow(long Id, string MetadataJson);

/// <summary>检索的调用者上下文（null = 管理员/系统调用，不做文档级授权过滤）</summary>
public sealed record RetrievalAcl(long UserId, IReadOnlyCollection<long> RoleIds);

/// <summary>
/// 检索安全范围：三条条件都在 SQL 层强制，向量路与关键词路共用同一份。
/// KbIds / DocumentIds 为 null 表示该条件不生效（管理员不过滤 / 未启用元数据过滤）。
/// </summary>
public sealed record RetrievalScope(
    IReadOnlyCollection<long>? KbIds,
    IReadOnlyCollection<long>? DocumentIds,
    RetrievalAcl? Acl);

/// <summary>操作审计分页条件</summary>
public sealed record AuditPageQuery(
    string? Category, long? UserId, bool? Success, string? Keyword,
    DateTime? From, DateTime? To, int Skip, int Take);

/// <summary>工具审批审计分页条件</summary>
public sealed record ApprovalPageQuery(
    string? Decision, long? SessionId, string? UserId, string? Keyword,
    DateTime? From, DateTime? To, int Skip, int Take);

public sealed record AuditLogPageResult(
    List<SysAuditLog> Items, int Total, int TodayCount, int TodayFailures);

public sealed record ApprovalLogPageResult(
    List<ToolApprovalLog> Items, int Total, int TodayCount, int TodayDenied);

/// <summary>台账聚合查询的原始行（列别名与属性名一致，供原生 SQL 映射）</summary>
public sealed record LedgerAggregateRow(
    long Rows, long NumericRows, decimal? Sum, decimal? Avg,
    decimal? MinNumeric, decimal? MaxNumeric, string? MinText, string? MaxText);
