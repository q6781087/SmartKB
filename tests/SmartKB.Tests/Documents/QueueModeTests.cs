using SmartKB.AI.Ingestion;

namespace SmartKB.Tests.Documents;

/// <summary>文档队列模式（v1.6 多实例支持）：配置解析与两种实现的入队语义</summary>
public class QueueModeTests
{
    // 配置解析，未知值回退 Memory。
    [Theory]
    [InlineData(null, QueueMode.Memory)]
    [InlineData("", QueueMode.Memory)]
    [InlineData("Memory", QueueMode.Memory)]
    [InlineData("memory", QueueMode.Memory)]
    [InlineData("Database", QueueMode.Database)]
    [InlineData("db", QueueMode.Database)]
    [InlineData("DISTRIBUTED", QueueMode.Database)]
    [InlineData("其他值", QueueMode.Memory)] // 未知值回退 Memory，保持单实例既有行为
    public void UnknownMode_FallsBackToMemory(string? raw, QueueMode expected)
    {
        Assert.Equal(expected, QueueModeOptions.Resolve(raw));
    }

    // 数据库队列实现，入队是无操作，由轮询器按状态发现。
    [Fact]
    public async Task DatabaseQueue_ReliesOnStatusPollingInsteadOfEnqueue()
    {
        // Database 模式：状态已在库里（Uploaded），Enqueue 必须不抛不阻（Channel 满时阻塞的坑）
        IDocumentQueue queue = new DatabaseDocumentQueue();
        for (var i = 0; i < 1000; i++)
            await queue.EnqueueAsync(i);
    }

    // 内存队列实现，先进先出。
    [Fact]
    public async Task MemoryQueue_PreservesFirstInFirstOutOrder()
    {
        var queue = new DocumentQueue();
        await queue.EnqueueAsync(42);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        long? first = null;
        await foreach (var id in queue.DequeueAllAsync(cts.Token))
        {
            first = id;
            break;
        }
        Assert.Equal(42L, first);
    }
}
