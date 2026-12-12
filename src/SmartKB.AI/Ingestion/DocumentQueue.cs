using System.Threading.Channels;
using SmartKB.Abstractions.Ingestion;

namespace SmartKB.AI.Ingestion;

/// <summary>文档处理队列（单实例内存队列；重启后由 Host 扫描 Uploaded/Parsing 状态恢复）</summary>
public class DocumentQueue : IDocumentQueue
{
    private readonly Channel<long> _channel = Channel.CreateBounded<long>(
        new BoundedChannelOptions(200) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    public ValueTask EnqueueAsync(long documentId) => _channel.Writer.WriteAsync(documentId);

    public IAsyncEnumerable<long> DequeueAllAsync(CancellationToken ct) =>
        _channel.Reader.ReadAllAsync(ct);
}

/// <summary>数据库队列模式下的入队句柄：状态已在库里（Uploaded），轮询器自动发现，无需额外动作</summary>
public sealed class DatabaseDocumentQueue : IDocumentQueue
{
    public ValueTask EnqueueAsync(long documentId) => ValueTask.CompletedTask;
}

/// <summary>队列模式</summary>
public enum QueueMode
{
    Memory,
    Database
}

/// <summary>解析 SmartKB:QueueMode 配置（默认 Memory，保持既有单实例行为）</summary>
public static class QueueModeOptions
{
    public static QueueMode Resolve(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "database" or "db" or "distributed" => QueueMode.Database,
        _ => QueueMode.Memory
    };
}
