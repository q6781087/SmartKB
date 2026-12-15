using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Embedding;
using SmartKB.Abstractions.Persistence;
using SmartKB.Domain.Entities;

namespace SmartKB.Application.Services;

/// <summary>持久化暂存、失败重试和跨实例原子激活；不会调用文档重解析或删除旧分块。</summary>
public sealed class EmbeddingRebuildService(
    IEmbeddingRebuildStore rebuild,
    ISettingsStore settings,
    IEmbeddingProviderFactory providers,
    LlmOptions baseline,
    SettingsCache cache,
    ILogger<EmbeddingRebuildService>? logger = null)
{
    public async Task QueueAsync(CancellationToken ct = default)
    {
        await using var gate = await rebuild.AcquireModelLockAsync(exclusive: true, ct);
        var job = await rebuild.GetLatestJobAsync(ct);
        if (job is not { Status: "pending" or "failed" })
            throw new BusinessRuleException("没有待应用的嵌入模型配置，或任务已经在运行");
        job.Status = "queued";
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        await rebuild.SaveChangesAsync(ct);
    }

    public async Task CancelAsync(CancellationToken ct = default)
    {
        await using var gate = await rebuild.AcquireModelLockAsync(exclusive: true, ct);
        var job = await rebuild.GetLatestJobAsync(ct);
        if (job is not { Status: "pending" or "failed" })
            throw new BusinessRuleException("只能放弃尚未开始或已失败的重建任务");
        job.Status = "cancelled";
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        await rebuild.SaveChangesAsync(ct);
    }

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        // 非 PostgreSQL 环境返回空操作句柄；抢不到选主锁返回 null，放弃本轮
        await using var workerLock = await rebuild.TryAcquireWorkerLockAsync(ct);
        if (workerLock is null) return;

        // 放弃配置后不再保留可能很大的暂存向量；失败任务保留用于重试。
        await rebuild.DeleteObsoleteVectorsAsync(ct);

        var job = await rebuild.GetNextClaimableJobAsync(ct);
        if (job is null) return;
        try
        {
            job.Status = "running";
            job.UpdatedAt = DateTime.UtcNow;
            await rebuild.SaveChangesAsync(ct);
            var options = LlmDefaults.Merge(baseline,
                LlmDefaults.Apply(LlmDefaults.FromOptions(baseline), ModelConfiguration.ReadPending(job)));
            var provider = providers.Create(options);
            while (true)
            {
                var batch = await MissingAsync(job.Id, ct);
                if (batch.Count > 0)
                {
                    var vectors = await provider.EmbedBatchAsync(batch.Select(c => c.Content).ToArray(), ct);
                    // 请求期间允许查询/入库；写暂存前再核对分块是否已被删除或重新生成。
                    await using var gate = await rebuild.AcquireModelLockAsync(exclusive: true, ct);
                    var ids = batch.Select(c => c.Id).ToArray();
                    var live = await rebuild.GetChunkContentsAsync(ids, ct);
                    var pending = new List<PendingVector>(batch.Count);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        var chunk = batch[i];
                        if (!live.TryGetValue(chunk.Id, out var current) || current != chunk.Content) continue;
                        pending.Add(new PendingVector(chunk.Id, Hash(chunk.Content), vectors[i]));
                    }
                    rebuild.AddVectors(job.Id, pending);
                    await rebuild.SaveChangesAsync(ct);
                    // 长任务不让暂存向量一直留在 ChangeTracker。
                    rebuild.DetachVectors();
                    job.Total = await rebuild.CountChunksAsync(ct);
                    job.Completed = await rebuild.CountVectorsAsync(job.Id, ct);
                    job.UpdatedAt = DateTime.UtcNow;
                    await rebuild.SaveChangesAsync(ct);
                    continue;
                }

                // 等待正在进行的查询/入库完成后，再检查期间产生的新分块。
                await using var activation = await rebuild.AcquireModelLockAsync(exclusive: true, ct);
                if ((await MissingAsync(job.Id, ct)).Count > 0) continue;
                await ActivateAsync(job, ct);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger?.LogError(ex, "嵌入重建任务失败 {JobId}", job.Id);
            // 不把第三方响应、请求头或密钥写进任务错误字段。
            rebuild.ClearChangeTracker();
            var failed = await rebuild.GetJobAsync(job.Id, ct);
            failed.Status = "failed";
            failed.Error = "重建失败，原模型与向量保持生效。请检查服务可用性、密钥和 1024 维输出后重试。";
            failed.UpdatedAt = DateTime.UtcNow;
            await rebuild.SaveChangesAsync(ct);
        }
    }

    private Task<List<ChunkTextRow>> MissingAsync(Guid jobId, CancellationToken ct) =>
        rebuild.ListMissingChunksAsync(jobId, 32, ct);

    private async Task ActivateAsync(EmbeddingRebuildJob job, CancellationToken ct)
    {
        await using var transaction = await rebuild.BeginTransactionAsync(ct);
        await rebuild.ActivateVectorsAsync(job.Id, ct);
        await ModelConfiguration.WriteAsync(settings, ModelConfiguration.ReadPending(job), ct);
        job.Status = "completed";
        job.Completed = job.Total = await rebuild.CountChunksAsync(ct);
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        await rebuild.SaveChangesAsync(ct);
        await rebuild.DeleteVectorsAsync(job.Id, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        cache.Invalidate();
    }

    private static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}

public sealed class EmbeddingRebuildHost(IServiceScopeFactory scopes, ILogger<EmbeddingRebuildHost> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<EmbeddingRebuildService>().RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "嵌入重建任务暂不可用，将在下次轮询恢复"); }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
