using SmartKB.Abstractions.Domain.Enums;

namespace SmartKB.Abstractions.Domain.Entities;

/// <summary>知识库文档</summary>
public class KbDocument
{
    public long Id { get; set; }

    public long KbId { get; set; }

    public KnowledgeBase? KnowledgeBase { get; set; }

    public string FileName { get; set; } = string.Empty;

    /// <summary>原始文件落盘相对路径</summary>
    public string FilePath { get; set; } = string.Empty;

    public DocumentType DocType { get; set; }

    public DocumentStatus Status { get; set; } = DocumentStatus.Uploaded;

    /// <summary>失败原因（Status=Failed 时）</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>客户自定义元数据（JSON，结构由知识库 FieldSchema 定义）</summary>
    public string MetadataJson { get; set; } = "{}";

    public long UploadedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? IndexedAt { get; set; }

    /// <summary>
    /// 同名替换关系：本文档上传时勾选了"替换旧版本"，指向被替换的旧文档（上传时已被置为 Disabled）。
    /// 入库成功后按此删除旧文档；入库失败时旧文档自动恢复 Indexed（回滚），关系保留供重试收尾。
    /// 逻辑引用不建外键：旧文档可能在等待期间被管理员手动删除，收尾按 Id 找不到就跳过。
    /// </summary>
    public long? ReplacesDocumentId { get; set; }

    /// <summary>
    /// 数据库队列租约持有者（实例 ID）；仅 Database 模式认领后的 Parsing 文档有值。
    /// 崩溃恢复只重置租约已过期的文档，避免误伤其他实例正在解析的任务。
    /// </summary>
    public string? LeaseOwner { get; set; }

    /// <summary>租约到期时间（UTC），由 PostgreSQL NOW() 统一计时；过期后可被重新认领</summary>
    public DateTime? LeaseExpiresAt { get; set; }
}

/// <summary>文档分块（RAG 检索单元）</summary>
public class KbChunk
{
    public long Id { get; set; }

    public long DocumentId { get; set; }

    public KbDocument? Document { get; set; }

    public long KbId { get; set; }

    /// <summary>分块序号（文档内递增，用于引用定位）</summary>
    public int Seq { get; set; }

    public string Content { get; set; } = string.Empty;

    public int TokenCount { get; set; }

    /// <summary>块级元数据（标题路径、页码等，JSON）</summary>
    public string MetadataJson { get; set; } = "{}";

    /// <summary>
    /// 1024 维向量，与智谱 embedding-3 (dims=1024) 和 bge-m3 对齐。
    /// 实体层只持有原始浮点数组，pgvector 的列映射与距离运算由 Infrastructure/AI 层负责。
    /// </summary>
    public float[]? Embedding { get; set; }
}

/// <summary>台账结构化行（Excel 逐行导入）</summary>
public class KbLedgerRow
{
    public long Id { get; set; }

    public long KbId { get; set; }

    public KnowledgeBase? KnowledgeBase { get; set; }

    public long SourceDocumentId { get; set; }

    public KbDocument? SourceDocument { get; set; }

    /// <summary>行数据（JSON，键 = 台账表头）</summary>
    public string RowDataJson { get; set; } = "{}";
}
