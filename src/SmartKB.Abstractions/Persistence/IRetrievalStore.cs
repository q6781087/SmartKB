namespace SmartKB.Abstractions.Persistence;

/// <summary>
/// 知识库检索的持久化端口：向量路与关键词路两条召回，外加召回所需的元数据。
///
/// 安全边界（都在 SQL 层强制，不是前端隐藏）：
/// 1. KbIds 由调用方从权限服务取得，null 表示管理员不过滤；
/// 2. DocumentIds 是元数据过滤/白名单算出的允许集合；
/// 3. 文档级授权（Acl）只让有授权记录的文档对白名单用户/角色可见。
///
/// 两条召回路径共用同一份条件构造（<see cref="RetrievalScope"/>），避免安全边界各自漂移。
/// 关键词抽取、元数据表达式匹配、RRF 融合等纯算法留在调用方，端口只负责取数。
/// </summary>
public interface IRetrievalStore : IStore
{
    /// <summary>是否关系型提供程序（InMemory 下不具备 pgvector 与全文检索能力）</summary>
    bool IsRelational { get; }

    /// <summary>
    /// 向量路：按 pgvector 余弦距离（&lt;=&gt;）升序取候选分块 Id，命中 HNSW 索引。
    /// 只返回 Id——打分与融合由 RRF 负责，与改造前一致。
    /// </summary>
    Task<List<long>> SearchVectorAsync(
        float[] queryEmbedding, RetrievalScope scope, int take, CancellationToken ct = default);

    /// <summary>
    /// 关键词路：tsvector 全文 + 精确词 ILIKE 兜底（中文），按 ts_rank 降序取候选分块 Id。
    /// keywords 由调用方从问题中抽取，端口负责拼装并参数化。
    /// </summary>
    Task<List<long>> SearchKeywordAsync(
        string question, IReadOnlyList<string> keywords, RetrievalScope scope, int take,
        CancellationToken ct = default);

    /// <summary>按分块 Id 取回完整内容与所属文件名（只对候选查询，不重复算向量）</summary>
    Task<List<ChunkContentRow>> ListChunkContentsAsync(
        IReadOnlyCollection<long> chunkIds, CancellationToken ct = default);

    /// <summary>检索范围内各知识库的过滤字段配置 JSON（解析与白名单校验在调用方）</summary>
    Task<List<string>> ListFieldSchemasAsync(
        IReadOnlyCollection<long>? accessibleKbIds, CancellationToken ct = default);

    /// <summary>
    /// 元数据粗筛：在权限范围内按 probe 做 SQL 字面预筛（null 表示不预筛），
    /// 返回 (Id, 元数据 JSON) 供调用方按全部条件精确比对。
    /// </summary>
    Task<List<DocumentMetaRow>> ListDocumentMetaAsync(
        IReadOnlyCollection<long>? accessibleKbIds, string? probe, CancellationToken ct = default);

    /// <summary>是否存在任意文档级授权记录（没有则整条 ACL 分支可跳过）</summary>
    Task<bool> AnyDocumentGrantAsync(CancellationToken ct = default);
}
