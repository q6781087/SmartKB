namespace SmartKB.Infrastructure.Persistence;

/// <summary>
/// 数据库队列的 SQL 语句集中定义，便于文本测试锁定并发语义。
/// 认领、恢复、续租都以 PostgreSQL 服务器时间 NOW() 为唯一时钟基准，
/// 避免多实例本地时钟漂移导致租约判断错乱。
/// </summary>
internal static class QueueSql
{
    /// <summary>
    /// 认领：FOR UPDATE SKIP LOCKED 保证多实例不重复消费；
    /// 状态推进与租约写入在同一条 UPDATE 内原子完成，杜绝「认领了但没租约」的窗口。
    /// </summary>
    public const string ClaimNext = """
        UPDATE kb_documents SET "Status" = 1,
            "LeaseOwner" = @owner,
            "LeaseExpiresAt" = NOW() + (@leaseSeconds * interval '1 second')
        WHERE "Id" = (
            SELECT "Id" FROM kb_documents
            WHERE "Status" = 0
            ORDER BY "Id"
            FOR UPDATE SKIP LOCKED LIMIT 1
        )
        RETURNING "Id";
        """;

    /// <summary>
    /// 崩溃恢复：只重置租约已过期（或旧数据无租约）的 Parsing 文档。
    /// 租约未过期的文档归其他存活实例所有，任何实例重启都不能碰。
    /// </summary>
    public const string RecoverStaleParsing = """
        UPDATE kb_documents SET "Status" = 0,
            "ErrorMessage" = NULL,
            "LeaseOwner" = NULL,
            "LeaseExpiresAt" = NULL
        WHERE "Status" = 1
          AND ("LeaseExpiresAt" IS NULL OR "LeaseExpiresAt" < NOW());
        """;

    /// <summary>续租：条件更新，租约已不属于本实例时返回 0 行</summary>
    public const string RenewLease = """
        UPDATE kb_documents
        SET "LeaseExpiresAt" = NOW() + (@leaseSeconds * interval '1 second')
        WHERE "Id" = @id AND "Status" = 1 AND "LeaseOwner" = @owner;
        """;

    /// <summary>释放租约：仅清本实例持有的租约，不碰已经易主的行</summary>
    public const string ReleaseLease = """
        UPDATE kb_documents
        SET "LeaseOwner" = NULL, "LeaseExpiresAt" = NULL
        WHERE "Id" = @id AND "LeaseOwner" = @owner;
        """;
}
