namespace SmartKB.Abstractions.Ingestion;

/// <summary>
/// 文档处理队列抽象（P2 多实例支持）。
/// Memory：进程内 Channel，单实例默认；Database：复用 kb_documents 状态机，
/// 由 Host 轮询以 PostgreSQL FOR UPDATE SKIP LOCKED 认领，多实例安全。
/// </summary>
public interface IDocumentQueue
{
    /// <summary>文档已建档（Status=Uploaded）后触发消费；Database 实现是 no-op（轮询器按状态发现）</summary>
    ValueTask EnqueueAsync(long documentId);
}
