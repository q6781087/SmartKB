using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Embedding;
using SmartKB.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Application.Services;

/// <summary>持久化暂存、失败重试和跨实例原子激活；不会调用文档重解析或删除旧分块。</summary>
public sealed class EmbeddingRebuildService(
    SmartKbDbContext db, IHttpClientFactory clients, LlmOptions baseline, SettingsCache cache,
    ILogger<EmbeddingRebuildService>? logger = null)
{
    public async Task QueueAsync(CancellationToken ct = default)
    {
        await using var gate = await EmbeddingModelLock.AcquireAsync(db, exclusive: true, ct);
        var job = await ModelConfiguration.LatestAsync(db, ct);
        if (job is not { Status: "pending" or "failed" })
            throw new BusinessRuleException("没有待应用的嵌入模型配置，或任务已经在运行");
        job.Status = "queued";
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task CancelAsync(CancellationToken ct = default)
    {
        await using var gate = await EmbeddingModelLock.AcquireAsync(db, exclusive: true, ct);
        var job = await ModelConfiguration.LatestAsync(db, ct);
        if (job is not { Status: "pending" or "failed" })
            throw new BusinessRuleException("只能放弃尚未开始或已失败的重建任务");
        job.Status = "cancelled";
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        var relational = db.Database.IsNpgsql();
        var owner = false;
        if (relational) await db.Database.OpenConnectionAsync(ct);
        try
        {
            if (relational)
            {
                owner = await db.Database.SqlQueryRaw<bool>(
                    "SELECT pg_try_advisory_lock(7364201025) AS \"Value\"").SingleAsync(ct);
                if (!owner) return;
            }
            // 放弃配置后不再保留可能很大的暂存向量；失败任务保留用于重试。
            var obsolete = db.EmbeddingRebuildVectors.Where(v => db.EmbeddingRebuildJobs.Any(j =>
                j.Id == v.JobId && (j.Status == "cancelled" || j.Status == "completed")));
            if (relational) await obsolete.ExecuteDeleteAsync(ct);
            else
            {
                db.EmbeddingRebuildVectors.RemoveRange(await obsolete.ToListAsync(ct));
                await db.SaveChangesAsync(ct);
            }
            var job = await db.EmbeddingRebuildJobs.OrderBy(j => j.CreatedAt)
                .FirstOrDefaultAsync(j => j.Status == "queued" || j.Status == "running", ct);
            if (job is null) return;
            try
            {
                job.Status = "running";
                job.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                var options = LlmDefaults.Merge(baseline,
                    LlmDefaults.Apply(LlmDefaults.FromOptions(baseline), ModelConfiguration.ReadPending(job)));
                var provider = new OpenAiEmbeddingProvider(clients, options);
                while (true)
                {
                    var batch = await MissingAsync(job.Id, ct);
                    if (batch.Count > 0)
                    {
                        var vectors = await provider.EmbedBatchAsync(batch.Select(c => c.Content).ToArray(), ct);
                        // 请求期间允许查询/入库；写暂存前再核对分块是否已被删除或重新生成。
                        await using var gate = await EmbeddingModelLock.AcquireAsync(db, exclusive: true, ct);
                        var ids = batch.Select(c => c.Id).ToArray();
                        var live = await db.Chunks.AsNoTracking().Where(c => ids.Contains(c.Id))
                            .Select(c => new { c.Id, c.Content }).ToDictionaryAsync(c => c.Id, ct);
                        for (var i = 0; i < batch.Count; i++)
                        {
                            var chunk = batch[i];
                            if (!live.TryGetValue(chunk.Id, out var current) || current.Content != chunk.Content) continue;
                            db.EmbeddingRebuildVectors.Add(new EmbeddingRebuildVector
                            {
                                JobId = job.Id, ChunkId = chunk.Id, ContentHash = Hash(chunk.Content),
                                Embedding = new Pgvector.Vector(vectors[i])
                            });
                        }
                        await db.SaveChangesAsync(ct);
                        // 长任务不让暂存向量一直留在 ChangeTracker。
                        foreach (var entry in db.ChangeTracker.Entries<EmbeddingRebuildVector>().ToArray())
                            entry.State = EntityState.Detached;
                        job.Total = await db.Chunks.CountAsync(ct);
                        job.Completed = await db.EmbeddingRebuildVectors.CountAsync(v => v.JobId == job.Id, ct);
                        job.UpdatedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync(ct);
                        continue;
                    }

                    // 等待正在进行的查询/入库完成后，再检查期间产生的新分块。
                    await using var activation = await EmbeddingModelLock.AcquireAsync(db, exclusive: true, ct);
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
                db.ChangeTracker.Clear();
                var failed = await db.EmbeddingRebuildJobs.SingleAsync(j => j.Id == job.Id, ct);
                failed.Status = "failed";
                failed.Error = "重建失败，原模型与向量保持生效。请检查服务可用性、密钥和 1024 维输出后重试。";
                failed.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            if (relational)
            {
                try
                {
                    if (owner) await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(7364201025)", CancellationToken.None);
                }
                finally { await db.Database.CloseConnectionAsync(); }
            }
        }
    }

    private Task<List<ChunkText>> MissingAsync(Guid jobId, CancellationToken ct) => db.Chunks.AsNoTracking()
        .Where(c => !db.EmbeddingRebuildVectors.Any(v => v.JobId == jobId && v.ChunkId == c.Id))
        .OrderBy(c => c.Id).Select(c => new ChunkText(c.Id, c.Content)).Take(32).ToListAsync(ct);

    private async Task ActivateAsync(EmbeddingRebuildJob job, CancellationToken ct)
    {
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE kb_chunks AS c SET "Embedding" = v."Embedding"
                FROM sys_embedding_rebuild_vectors AS v
                WHERE v."JobId" = {job.Id} AND v."ChunkId" = c."Id"
                """, ct);
        await ModelConfiguration.WriteAsync(db, ModelConfiguration.ReadPending(job), ct);
        job.Status = "completed";
        job.Completed = job.Total = await db.Chunks.CountAsync(ct);
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (db.Database.IsRelational())
            await db.EmbeddingRebuildVectors.Where(v => v.JobId == job.Id).ExecuteDeleteAsync(ct);
        else
        {
            db.EmbeddingRebuildVectors.RemoveRange(await db.EmbeddingRebuildVectors.Where(v => v.JobId == job.Id).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
        cache.Invalidate();
    }

    private static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    private sealed record ChunkText(long Id, string Content);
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
