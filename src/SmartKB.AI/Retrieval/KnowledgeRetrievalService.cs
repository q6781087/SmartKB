using System.Text.Json;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Embedding;
using SmartKB.Abstractions.Persistence;
using SmartKB.AI.Embedding;

namespace SmartKB.AI.Retrieval;

/// <summary>检索结果片段（引用溯源最小单元）</summary>
public record RetrievedChunk(
    long ChunkId,
    long DocumentId,
    string FileName,
    int Seq,
    string Content,
    string? Title,
    float Score);

/// <summary>
/// 知识库检索：向量余弦 +（可选）PostgreSQL 全文/精确词双路，RRF 融合 + 可选重排。
///
/// 安全边界（都在数据层强制，不是前端隐藏）：
/// 1. accessibleKbIds 由调用方从 IPermissionService 取得，null 表示管理员不过滤；
/// 2. 元数据过滤先算出允许的 documentId 集合，两路召回都带 DocumentId 白名单条件；
/// 3. 文档级授权（v1.6）：有授权记录的文档仅白名单用户/角色可见，无记录的文档跟随库权限。
///
/// 纯算法（关键词抽取 / 元数据表达式匹配 / RRF 融合）留在本层，取数走 IRetrievalStore，
/// 两条召回路径的 SQL 条件由 Store 共用同一份构造，避免安全边界漂移。
/// </summary>
public interface IKnowledgeRetrievalService
{
    Task<List<RetrievedChunk>> SearchAsync(
        string question, List<long>? accessibleKbIds, int topK = 8, CancellationToken ct = default);

    Task<List<RetrievedChunk>> SearchAsync(
        string question, List<long>? accessibleKbIds, int topK,
        IReadOnlyList<MetadataFilter>? filters, CancellationToken ct = default);

    /// <summary>带调用者身份的检索：文档级授权在此强制（caller=null 视为管理员）</summary>
    Task<List<RetrievedChunk>> SearchAsync(
        string question, List<long>? accessibleKbIds, int topK,
        IReadOnlyList<MetadataFilter>? filters, Tools.ToolCaller? caller, CancellationToken ct = default);

    /// <summary>当前检索范围内，客户配置为 filterable 的字段（供工具描述与白名单校验）</summary>
    Task<List<FilterableField>> GetFilterableFieldsAsync(
        List<long>? accessibleKbIds, CancellationToken ct = default);
}

public class KnowledgeRetrievalService(
    IRetrievalStore store,
    IUserStore users,
    IEmbeddingProvider embeddingProvider,
    IRagSettingsProvider settingsProvider,
    IRerankService rerank) : IKnowledgeRetrievalService
{
    public Task<List<RetrievedChunk>> SearchAsync(
        string question, List<long>? accessibleKbIds, int topK = 8, CancellationToken ct = default)
        => SearchAsync(question, accessibleKbIds, topK, null, null, ct);

    public Task<List<RetrievedChunk>> SearchAsync(
        string question, List<long>? accessibleKbIds, int topK,
        IReadOnlyList<MetadataFilter>? filters, CancellationToken ct = default)
        => SearchAsync(question, accessibleKbIds, topK, filters, null, ct);

    public async Task<List<RetrievedChunk>> SearchAsync(
        string question, List<long>? accessibleKbIds, int topK,
        IReadOnlyList<MetadataFilter>? filters, Tools.ToolCaller? caller, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(question)) return [];
        if (accessibleKbIds is { Count: 0 }) return [];
        // 配置解析、查询向量和数据库向量读取必须处于同一代，跨实例切换也不能混用。
        await using var modelLock = await store.AcquireModelLockAsync(ct: ct);

        var settings = await settingsProvider.GetAsync(ct);
        var finalTopK = topK > 0 ? Math.Min(topK, 30) : Math.Min(settings.TopK, 30);
        var candidateK = Math.Clamp(Math.Max(settings.CandidateTopK, finalTopK * 2), finalTopK, 100);

        // ---------- 1. 元数据过滤：校验白名单 → 解析出允许检索的文档 ID 集合 ----------
        List<long>? allowedDocIds = null;
        if (settings.MetadataFilterEnabled && filters is { Count: > 0 })
        {
            var fields = await GetFilterableFieldsAsync(accessibleKbIds, ct);
            MetadataFilterEngine.Validate(filters, fields); // 非法字段/操作符直接抛，由工具转成可读提示
            allowedDocIds = await ResolveAllowedDocumentIdsAsync(accessibleKbIds, filters, ct);
            if (allowedDocIds.Count == 0) return [];
        }

        // ---------- 1.5 文档级授权：有授权记录的文档仅白名单用户/角色可见 ----------
        var acl = await ResolveDocAclAsync(accessibleKbIds, caller, ct);
        var scope = new RetrievalScope(accessibleKbIds, allowedDocIds, acl);

        // ---------- 2. 向量路（原生 SQL，pgvector HNSW 索引） ----------
        var vectors = await embeddingProvider.EmbedBatchAsync([question.Trim()], ct);
        var vectorIds = await store.SearchVectorAsync(vectors[0], scope, candidateK, ct);

        if (vectorIds.Count == 0 && !settings.HybridEnabled) return [];

        // ---------- 3. 关键词路（原生 SQL：tsvector + 精确词 ILIKE 兜底） ----------
        List<long> keywordIds = [];
        if (settings.HybridEnabled && store.IsRelational)
        {
            var keywords = HybridFusion.ExtractKeywords(question);
            keywordIds = await store.SearchKeywordAsync(question, keywords, scope, candidateK, ct);
        }

        if (vectorIds.Count == 0 && keywordIds.Count == 0) return [];

        // ---------- 4. RRF 融合 ----------
        var fused = keywordIds.Count > 0
            ? HybridFusion.RrfFuse(vectorIds, keywordIds, settings.RrfK)
            : HybridFusion.Single(vectorIds, settings.RrfK);

        var poolSize = settings.RerankEnabled
            ? Math.Max(settings.RerankTopN, finalTopK)
            : finalTopK;
        var pool = fused.Take(Math.Max(poolSize, finalTopK)).ToList();
        var poolIds = pool.Select(p => p.ChunkId).ToList();

        // ---------- 5. 取回完整内容（只对候选 ID 查询，不重复算向量） ----------
        var rows = await store.ListChunkContentsAsync(poolIds, ct);

        var byId = rows.ToDictionary(r => r.Id);
        var scoreById = pool.ToDictionary(p => p.ChunkId, p => (float)Math.Min(1.0, p.Score * 60));

        // ---------- 6. 可选重排（失败降级由 RerankService 内部保证） ----------
        var orderedIds = poolIds.Where(byId.ContainsKey).ToList();
        if (settings.RerankEnabled && orderedIds.Count > 1)
        {
            var candidates = orderedIds.Select(id =>
                new RerankCandidate(id, byId[id].Content, scoreById.GetValueOrDefault(id))).ToList();
            var ranked = await rerank.RerankAsync(
                settings.RerankProvider, question, candidates, finalTopK, ct);
            var rankedSet = ranked.Where(byId.ContainsKey).ToList();
            // 重排结果不足时，用融合顺序补齐，保证不因外部服务少返回而丢内容
            orderedIds = rankedSet.Concat(orderedIds.Where(id => !rankedSet.Contains(id))).ToList();
        }

        return [.. orderedIds.Take(finalTopK).Select(id =>
        {
            var r = byId[id];
            string? title = null;
            try
            {
                using var meta = JsonDocument.Parse(r.MetadataJson);
                if (meta.RootElement.TryGetProperty("title", out var t)) title = t.GetString();
            }
            catch (JsonException) { /* 元数据非 JSON 时忽略 */ }

            return new RetrievedChunk(
                r.Id, r.DocumentId, r.FileName, r.Seq, r.Content, title,
                scoreById.GetValueOrDefault(id));
        })];
    }

    public async Task<List<FilterableField>> GetFilterableFieldsAsync(
        List<long>? accessibleKbIds, CancellationToken ct = default)
    {
        var schemas = await store.ListFieldSchemasAsync(accessibleKbIds, ct);
        return MetadataFilterEngine.ParseFilterableFields(schemas);
    }

    /// <summary>
    /// 元数据过滤下推：先用第一个过滤值做 SQL 字面粗筛（strpos/LIKE），
    /// 再在内存按 JSON 精确比对全部条件，得到允许检索的文档 ID 集合。
    /// 权限范围（KbId）在这一步同样强制，避免跨库读元数据。
    /// </summary>
    private async Task<List<long>> ResolveAllowedDocumentIdsAsync(
        List<long>? accessibleKbIds, IReadOnlyList<MetadataFilter> filters, CancellationToken ct)
    {
        var probe = filters.Select(f => f.Value.Trim())
            .FirstOrDefault(v => v.Length >= 2 && v.Length <= 128);

        var docs = await store.ListDocumentMetaAsync(accessibleKbIds, probe, ct);
        return [.. docs
            .Where(d => MetadataFilterEngine.Matches(d.MetadataJson, filters))
            .Select(d => d.Id)];
    }

    /// <summary>
    /// 文档级授权：存在授权记录时按调用者解析；管理员 / 系统调用 / 全库无授权记录时不启用。
    /// </summary>
    private async Task<RetrievalAcl?> ResolveDocAclAsync(
        List<long>? kbScope, Tools.ToolCaller? caller, CancellationToken ct)
    {
        if (caller is null || caller.IsAdmin || kbScope is { Count: 0 }) return null;
        if (!await store.AnyDocumentGrantAsync(ct)) return null;

        var roleIds = await users.ListRoleIdsAsync(caller.UserId, ct);
        return new RetrievalAcl(caller.UserId, roleIds.ToHashSet());
    }
}
