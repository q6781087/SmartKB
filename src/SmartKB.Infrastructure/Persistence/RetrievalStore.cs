using Microsoft.EntityFrameworkCore;
using Pgvector;
using SmartKB.Abstractions.Persistence;
using SmartKB.Abstractions.Domain.Enums;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>
/// 检索取数的持久化实现：向量路（pgvector 余弦距离）与关键词路（tsvector + ILIKE 兜底）。
///
/// 两条召回路径共用 <see cref="BuildScopeSql"/> 构造的权限 / 元数据白名单 / 文档级授权条件，
/// 确保安全边界不会各自漂移。ID 集合用数组参数（= ANY）而非 IN 列表：
/// 无参数个数上限，也不会出现空列表的语法错误。
/// </summary>
public sealed class RetrievalStore(SmartKbDbContext db) : StoreBase(db), IRetrievalStore
{
    public bool IsRelational => Db.Database.IsRelational();

    /// <summary>
    /// 检索只认已入库文档的分块。分块表里可能存在"死内容"：
    /// 入库中途失败残留的半套分块、软下线（Disabled）文档的向量——文档状态说它不可用，
    /// 检索就不能把它当答案。两条召回路径各自内联同一片段（SQL 模板是普通原始字符串，
    /// 提成常量是为了测试能断言过滤条件没有被两条路径漏掉）。
    /// </summary>
    internal const string StatusFilterFragment = "\"Status\" = @idxStatus";

    /// <summary>向量路召回 SQL</summary>
    internal const string VectorSearchSql = """
        SELECT "Id" FROM kb_chunks
        WHERE {kbFilter} AND {docFilter} AND {aclFilter}
          AND "DocumentId" IN (SELECT "Id" FROM kb_documents WHERE "Status" = @idxStatus)
        ORDER BY "Embedding" <=> @qvec
        LIMIT @take
        """;

    /// <summary>关键词路召回 SQL（表达式须与迁移里的 GIN 索引一致，见方法内注释）</summary>
    internal const string KeywordSearchSqlTemplate = """
        SELECT "Id" FROM kb_chunks
        WHERE {kbFilter} AND {docFilter} AND {aclFilter}
          AND "DocumentId" IN (SELECT "Id" FROM kb_documents WHERE "Status" = @idxStatus)
          AND (
            to_tsvector('simple'::regconfig, "Content") @@ websearch_to_tsquery('simple'::regconfig, @q)
            {likeClauses}
          )
        ORDER BY ts_rank(to_tsvector('simple'::regconfig, "Content"),
                         websearch_to_tsquery('simple'::regconfig, @q)) DESC, "Id"
        LIMIT @take
        """;

    public Task<List<ChunkContentRow>> ListChunkContentsAsync(
        IReadOnlyCollection<long> chunkIds, CancellationToken ct = default)
    {
        if (chunkIds.Count == 0) return Task.FromResult<List<ChunkContentRow>>([]);

        var ids = chunkIds.ToList();
        return Db.Chunks.AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .Join(Db.Documents, c => c.DocumentId, d => d.Id, (c, d) => new
            {
                c.Id, c.DocumentId, c.Seq, c.Content, c.MetadataJson, d.FileName
            })
            .Select(r => new ChunkContentRow(
                r.Id, r.DocumentId, r.Seq, r.Content, r.MetadataJson, r.FileName))
            .ToListAsync(ct);
    }

    public async Task<List<string>> ListFieldSchemasAsync(
        IReadOnlyCollection<long>? accessibleKbIds, CancellationToken ct = default)
    {
        var query = Db.KnowledgeBases.AsNoTracking();
        if (accessibleKbIds is not null)
            query = query.Where(k => accessibleKbIds.Contains(k.Id));

        return await query.Select(k => k.FieldSchemaJson).ToListAsync(ct);
    }

    public async Task<List<DocumentMetaRow>> ListDocumentMetaAsync(
        IReadOnlyCollection<long>? accessibleKbIds, string? probe, CancellationToken ct = default)
    {
        var query = Db.Documents.AsNoTracking();
        if (accessibleKbIds is not null)
            query = query.Where(d => accessibleKbIds.Contains(d.KbId));
        if (probe is not null)
            query = query.Where(d => d.MetadataJson.Contains(probe));

        var rows = await query
            .Select(d => new { d.Id, d.MetadataJson })
            .ToListAsync(ct);

        return [.. rows.Select(r => new DocumentMetaRow(r.Id, r.MetadataJson))];
    }

    public Task<bool> AnyDocumentGrantAsync(CancellationToken ct = default) =>
        Db.DocumentGrants.AsNoTracking().AnyAsync(ct);

    public Task<List<long>> SearchVectorAsync(
        float[] queryEmbedding, RetrievalScope scope, int take, CancellationToken ct = default)
    {
        if (scope.KbIds is { Count: 0 } || scope.DocumentIds is { Count: 0 })
            return Task.FromResult<List<long>>([]);

        var plan = BuildScopeSql(scope);
        return ExecuteIdQueryAsync(VectorSearchSql, plan, take,
            [("qvec", new Vector(queryEmbedding)), ("idxStatus", (int)DocumentStatus.Indexed)], ct);
    }

    public Task<List<long>> SearchKeywordAsync(
        string question, IReadOnlyList<string> keywords, RetrievalScope scope, int take,
        CancellationToken ct = default)
    {
        if (scope.KbIds is { Count: 0 } || scope.DocumentIds is { Count: 0 })
            return Task.FromResult<List<long>>([]);

        // 表达式必须与迁移里的 GIN 索引完全一致，否则索引不命中、退化成全表 tsvector 计算：
        //   to_tsvector('simple'::regconfig, "Content")  （两参数 IMMUTABLE 版本）
        var clauses = new List<string>();
        for (var i = 0; i < keywords.Count; i++)
            clauses.Add($"OR \"Content\" ILIKE @kw{i}");

        var sql = KeywordSearchSqlTemplate.Replace("{likeClauses}", string.Join(" ", clauses));

        var extra = new List<(string Name, object Value)>
        {
            ("q", question.Length > 512 ? question[..512] : question),
            ("idxStatus", (int)DocumentStatus.Indexed)
        };
        for (var i = 0; i < keywords.Count; i++)
            extra.Add(($"kw{i}", $"%{keywords[i]}%"));

        return ExecuteIdQueryAsync(sql, BuildScopeSql(scope), take, extra, ct);
    }

    private async Task<List<long>> ExecuteIdQueryAsync(
        string sql, ScopeSql plan, int take,
        IReadOnlyList<(string Name, object Value)> extra, CancellationToken ct)
    {
        var conn = Db.Database.GetDbConnection();
        var closeAfter = conn.State != System.Data.ConnectionState.Open;
        if (closeAfter) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = conn.CreateCommand();

            void AddParam(string name, object value)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name.TrimStart('@');
                p.Value = value;
                cmd.Parameters.Add(p);
            }

            foreach (var (name, value) in extra) AddParam(name, value);
            AddParam("take", take);
            foreach (var (name, value) in plan.Parameters) AddParam(name, value);

            cmd.CommandText = sql
                .Replace("{kbFilter}", plan.KbFilter)
                .Replace("{docFilter}", plan.DocFilter)
                .Replace("{aclFilter}", plan.AclFilter);

            var ids = new List<long>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                ids.Add(reader.GetInt64(0));
            return ids;
        }
        finally
        {
            if (closeAfter) await conn.CloseAsync();
        }
    }

    /// <summary>
    /// 权限范围 / 元数据白名单 / 文档级授权的 SQL 片段与参数，供两条召回路径共用。
    /// </summary>
    private static ScopeSql BuildScopeSql(RetrievalScope scope)
    {
        var parameters = new List<(string Name, object Value)>();

        string kbFilter = "TRUE";
        if (scope.KbIds is not null)
        {
            parameters.Add(("@kbIds", scope.KbIds.ToArray()));
            kbFilter = "\"KbId\" = ANY(@kbIds)";
        }

        string docFilter = "TRUE";
        if (scope.DocumentIds is not null)
        {
            parameters.Add(("@docIds", scope.DocumentIds.ToArray()));
            docFilter = "\"DocumentId\" = ANY(@docIds)";
        }

        // 文档级授权：有授权记录的文档仅白名单可见（子查询下推，不物化 ID 列表）
        string aclFilter = "TRUE";
        if (scope.Acl is { } acl)
        {
            parameters.Add(("@aclUid", acl.UserId));
            var aclConds = new List<string> { "\"UserId\" = @aclUid" };
            if (acl.RoleIds.Count > 0)
            {
                var roleNames = new List<string>();
                var i = 0;
                foreach (var roleId in acl.RoleIds)
                {
                    var n = $"@aclr{i++}";
                    parameters.Add((n, roleId));
                    roleNames.Add(n);
                }
                aclConds.Add($"\"RoleId\" IN ({string.Join(",", roleNames)})");
            }
            var granted = $"SELECT \"DocumentId\" FROM kb_document_grants WHERE {string.Join(" OR ", aclConds)}";
            aclFilter = "(\"DocumentId\" NOT IN (SELECT \"DocumentId\" FROM kb_document_grants) " +
                        $"OR \"DocumentId\" IN ({granted}))";
        }

        return new ScopeSql(kbFilter, docFilter, aclFilter, parameters);
    }

    private sealed record ScopeSql(
        string KbFilter, string DocFilter, string AclFilter,
        IReadOnlyList<(string Name, object Value)> Parameters);
}
