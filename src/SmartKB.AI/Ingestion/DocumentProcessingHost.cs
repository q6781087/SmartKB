using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.AI.Ingestion;

/// <summary>
/// 后台消费：逐个处理队列中的文档。
/// Memory 模式：启动时扫描 Uploaded/Parsing 状态的历史文档重新入队（进程重启自恢复）。
/// Database 模式（v1.6 多实例支持）：轮询认领 Uploaded 文档，
/// 以 PostgreSQL FOR UPDATE SKIP LOCKED 逐条抢占——多实例不会重复消费。
/// </summary>
public class DocumentProcessingHost(
    DocumentQueue memoryQueue,
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<DocumentProcessingHost> logger) : BackgroundService
{
    private static readonly TimeSpan DbPollInterval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var mode = QueueModeOptions.Resolve(configuration["SmartKB:QueueMode"]);
        if (mode == QueueMode.Database)
        {
            await ConsumeDatabaseAsync(stoppingToken);
            return;
        }

        // ---------- Memory 模式：启动恢复 + Channel 消费 ----------
        try
        {
            using var scope = scopeFactory.CreateScope();
            var queue = scope.ServiceProvider.GetRequiredService<IDocumentQueueStore>();
            var pending = await queue.ListPendingIdsAsync(stoppingToken);

            foreach (var id in pending)
                await memoryQueue.EnqueueAsync(id);

            if (pending.Count > 0)
                logger.LogInformation("恢复 {Count} 个待处理文档", pending.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "启动恢复待处理文档失败（数据库暂不可用？）");
        }

        await foreach (var documentId in memoryQueue.DequeueAllAsync(stoppingToken))
        {
            await ProcessOneAsync(documentId, stoppingToken);
        }
    }

    /// <summary>
    /// Database 模式消费循环：单条 SQL 认领（Uploaded → Parsing 并打租约），抢不到就休眠。
    /// 过期租约由周期性恢复归还，不依赖「有实例重启」；租约未过期的文档不会被任何实例误伤。
    /// </summary>
    private async Task ConsumeDatabaseAsync(CancellationToken stoppingToken)
    {
        var lease = configuration.ResolveIngestionLease();
        var owner = WorkerIdentity.InstanceId;
        var recoveryInterval = TimeSpan.FromSeconds(lease.RecoveryIntervalSeconds);
        logger.LogInformation("文档队列运行于 Database 模式（多实例租约 {Lease}s / 恢复扫描 {Interval}s）",
            lease.LeaseSeconds, lease.RecoveryIntervalSeconds);

        // 首次循环立即恢复一次，此后每 RecoveryIntervalSeconds 扫描一次。
        // 崩溃后即使没有实例重启，僵尸 Parsing 也会在租约到期后自动回到队列。
        var lastRecovery = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (DateTimeOffset.UtcNow - lastRecovery >= recoveryInterval)
            {
                lastRecovery = DateTimeOffset.UtcNow;
                await TryRecoverAsync(stoppingToken);
            }

            long? claimed = null;
            try
            {
                using var scope = scopeFactory.CreateScope();
                var queue = scope.ServiceProvider.GetRequiredService<IDocumentQueueStore>();
                if (queue.IsRelational)
                    claimed = await queue.ClaimNextAsync(owner, lease.LeaseSeconds, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 数据库暂不可用：记日志退避重试，不让宿主进程退出
                logger.LogWarning(ex, "文档队列认领失败，{Interval}s 后重试", DbPollInterval.TotalSeconds);
            }

            if (claimed is not { } documentId)
            {
                await Task.Delay(DbPollInterval, stoppingToken);
                continue;
            }

            await ProcessOneAsync(documentId, stoppingToken);
        }
    }

    private async Task TryRecoverAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var queue = scope.ServiceProvider.GetRequiredService<IDocumentQueueStore>();
            if (!queue.IsRelational) return;

            var recovered = await queue.RecoverStaleParsingAsync(stoppingToken);
            if (recovered > 0)
                logger.LogInformation("崩溃恢复：{Count} 个租约过期的 Parsing 文档已放回队列", recovered);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "崩溃恢复扫描失败，跳过（正常运行中的文档不受影响）");
        }
    }

    private async Task ProcessOneAsync(long documentId, CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var ingest = scope.ServiceProvider.GetRequiredService<IDocumentIngestionService>();
            await ingest.IngestAsync(documentId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 状态与错误信息已在 IngestAsync 内落库，这里只记日志继续消费
            logger.LogWarning(ex, "文档 {DocumentId} 入库流水线异常，已标记 Failed", documentId);
        }
    }
}
