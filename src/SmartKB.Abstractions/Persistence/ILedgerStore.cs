using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

/// <summary>
/// Excel 台账（kb_ledger_rows）的持久化端口。
///
/// SQL 仍由调用方的纯函数构造器（字段白名单 + 固定操作符 + 参数化）拼装，
/// 端口只负责执行与取回——保证"LLM 产出只作参数、不拼 SQL"这条安全边界不因分层而松动。
/// </summary>
public interface ILedgerStore : IStore
{
    /// <summary>是否关系型提供程序（InMemory 下不支持 jsonb 键展开与原生聚合）</summary>
    bool IsRelational { get; }

    /// <summary>该库全部行的 JSON 键（数据库端 jsonb_object_keys 展开，去重升序）</summary>
    Task<List<string>> ListFieldNamesAsync(long kbId, CancellationToken ct = default);

    /// <summary>该库全部行的 RowDataJson（非关系型提供程序下由调用方在内存解析键集合）</summary>
    Task<List<string>> ListRowJsonsAsync(long kbId, CancellationToken ct = default);

    /// <summary>执行已构造好的行查询 SQL（参数化）</summary>
    Task<List<KbLedgerRow>> QueryRowsAsync(
        string sql, IReadOnlyList<object> parameters, CancellationToken ct = default);

    /// <summary>执行已构造好的聚合 SQL（参数化），返回单行聚合结果</summary>
    Task<LedgerAggregateRow> AggregateAsync(
        string sql, IReadOnlyList<object> parameters, CancellationToken ct = default);

    /// <summary>该库来源文档是否存在授权记录（没有则非管理员不做文档级过滤）</summary>
    Task<bool> AnyDocumentGrantInKbAsync(long kbId, CancellationToken ct = default);
}
