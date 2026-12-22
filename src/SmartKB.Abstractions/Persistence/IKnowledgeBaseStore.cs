using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

/// <summary>知识库与其授权记录的持久化端口</summary>
public interface IKnowledgeBaseStore : IStore
{
    /// <summary>
    /// 知识库列表。isAdmin=false 时只返回 userId 直授权或其角色被授权的库。
    /// roleIds 由调用方按当前用户解析后传入，保持与改造前一致的查询形态。
    /// </summary>
    Task<List<KnowledgeBaseListRow>> ListAsync(
        long userId, IReadOnlyCollection<long> roleIds, bool isAdmin, CancellationToken ct = default);

    /// <summary>
    /// 按可见范围取 (Id, Name)，按 Id 升序；scope 为 null 表示不过滤（管理员）。
    /// </summary>
    Task<List<KnowledgeBaseBrief>> ListBriefAsync(
        IReadOnlyCollection<long>? scope, CancellationToken ct = default);

    /// <summary>按主键取知识库（跟踪实体）</summary>
    Task<KnowledgeBase?> FindAsync(long id, CancellationToken ct = default);

    /// <summary>按文档业务归属 KbId 统计，供更新回显和非空库删除检查使用。</summary>
    Task<int> CountDocumentsAsync(long kbId, CancellationToken ct = default);

    /// <summary>开启事务并锁定目标库，串行化同一库的管理写操作。非关系型测试返回 null。</summary>
    Task<ITransactionScope?> BeginWriteAsync(long kbId, CancellationToken ct = default);

    Task<bool> ExistsAsync(long id, CancellationToken ct = default);

    Task<bool> AnyByNameAsync(string name, CancellationToken ct = default);

    void Add(KnowledgeBase kb);

    void Remove(KnowledgeBase kb);
}

/// <summary>知识库文档级授权的持久化端口</summary>
public interface IDocumentStore : IStore
{
    /// <summary>
    /// 文档列表。canManage=false 时按文档级白名单过滤：
    /// 无授权记录的文档对所有人可见，有记录的仅白名单用户/角色可见。
    /// </summary>
    Task<List<DocumentListRow>> ListAsync(
        long kbId, long userId, IReadOnlyCollection<long> roleIds, bool canManage,
        CancellationToken ct = default);

    /// <summary>归属绑定查询：documentId 必须属于 kbId（跟踪实体）</summary>
    Task<KbDocument?> FindOwnedAsync(long kbId, long documentId, CancellationToken ct = default);

    /// <summary>
    /// 同库同名（文件名不分大小写）且已入库（Indexed）的文档，按 IndexedAt 降序。
    /// 用于同名替换：台账类文件更新时，旧版本必须先找到才能下线。
    /// </summary>
    Task<List<KbDocument>> ListIndexedByNameAsync(long kbId, string fileName, CancellationToken ct = default);

    void Add(KbDocument document);

    void Remove(KbDocument document);

    /// <summary>删除文档关联的分块、台账行与文档级授权（单条 SQL 批量删除）</summary>
    Task DeleteRelatedAsync(long documentId, CancellationToken ct = default);

    Task<List<KbDocumentGrant>> ListGrantsAsync(
        long documentId, bool tracking = false, CancellationToken ct = default);

    void AddGrants(IEnumerable<KbDocumentGrant> grants);

    void RemoveGrants(IEnumerable<KbDocumentGrant> grants);
}

/// <summary>知识库授权（KbPermission）的持久化端口</summary>
public interface IPermissionStore : IStore
{
    /// <summary>是否已存在同一 (KbId, UserId, RoleId) 的授权</summary>
    Task<bool> AnyAsync(long kbId, long? userId, long? roleId, CancellationToken ct = default);

    /// <summary>用户（直接或经角色）对某库是否持有授权；requireManage 时仅接受 Manage 级别</summary>
    Task<bool> AnyGrantAsync(
        long kbId, long userId, IReadOnlyCollection<long> roleIds, bool requireManage,
        CancellationToken ct = default);

    /// <summary>某库的全部授权记录（含用户与角色导航，供列表展示名称）</summary>
    Task<List<KbPermission>> ListByKbAsync(long kbId, CancellationToken ct = default);

    /// <summary>用户可访问的知识库 Id 集合（用户直授权 ∪ 角色授权）</summary>
    Task<List<long>> ListAccessibleKbIdsAsync(
        long userId, IReadOnlyCollection<long> roleIds, CancellationToken ct = default);

    /// <summary>回收授权时从数据库解析所属库，锁定后再读取该库内的记录。</summary>
    Task<long?> FindKbIdAsync(long id, CancellationToken ct = default);

    Task<KbPermission?> FindOwnedAsync(long kbId, long id, CancellationToken ct = default);

    void Add(KbPermission permission);

    void Remove(KbPermission permission);
}
