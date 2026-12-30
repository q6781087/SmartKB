using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SmartKB.AI.Chunking;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Embedding;
using SmartKB.Abstractions.Persistence;
using SmartKB.AI.Embedding;
using SmartKB.AI.Parsing;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.AI.Ingestion;

/// <summary>文档入库流水线：解析 → 切分 → 向量化 → 入库（状态流转）</summary>
public interface IDocumentIngestionService
{
    Task IngestAsync(long documentId, CancellationToken ct = default);
}

public class DocumentIngestionService(
    IIngestionStore store,
    IDocumentQueueStore queueStore,
    IEnumerable<IDocumentParser> parsers,
    TextChunker chunker,
    IEmbeddingProvider embedding,
    Parsing.IOcrClient ocrClient,
    IConfiguration configuration,
    ILogger<DocumentIngestionService> logger) : IDocumentIngestionService
{
    private const int EmbedBatchSize = 32;

    public async Task IngestAsync(long documentId, CancellationToken ct = default)
    {
        await using var modelLock = await store.AcquireModelLockAsync(ct: ct);
        var embeddingSnapshot = await embedding.SnapshotAsync(ct);
        var doc = await store.FindWithKnowledgeBaseAsync(documentId, ct)
            ?? throw new InvalidOperationException($"文档不存在：{documentId}");

        doc.Status = DocumentStatus.Parsing;
        doc.ErrorMessage = null;
        await store.SaveChangesAsync(ct);

        // 租约心跳：长文档（含 OCR、大批量嵌入）处理期间周期性续租；
        // 一旦续租返回 false（租约已被恢复并易主），立刻取消本实例写入，
        // 且绝不标 Failed / 清分块——那份文档已归另一个实例负责。
        var lease = configuration.ResolveIngestionLease();
        var owner = WorkerIdentity.InstanceId;
        var externalCt = ct;
        using var leaseLostCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var leaseLost = false;
        var renewTask = Task.CompletedTask;

        try
        {
            renewTask = RenewLoopAsync(documentId, owner, lease,
                onLeaseLost: () =>
                {
                    leaseLost = true;
                    leaseLostCts.Cancel();
                },
                leaseLostCts.Token);
            ct = leaseLostCts.Token;

            var parser = parsers.FirstOrDefault(p => p.DocType == doc.DocType)
                ?? throw new NotSupportedException($"不支持的文档类型：{doc.DocType}");

            // 1. 解析
            var parsed = await parser.ParseAsync(doc.FilePath, ct);

            // 1.5 OCR 补文本（可选，默认关闭）：解析出的文本过少的 PDF 视为疑似扫描件
            parsed = await TryOcrFallbackAsync(parsed, doc, ct);

            // 2. 清理旧分块（重试场景）；非关系型提供程序不支持 ExecuteDelete，由 Store 走通用路径
            await store.PurgeDerivedAsync(doc.Id, ct);

            // 3. 切分
            var chunks = chunker.Split(parsed, new ChunkOptions());
            if (chunks.Count == 0)
                throw new NotSupportedException("未提取到有效文本内容");

            // 4. 向量化（分批） + 5. 入库
            var seq = 0;
            foreach (var batch in chunks.Chunk(EmbedBatchSize))
            {
                ct.ThrowIfCancellationRequested();
                var vectors = await embeddingSnapshot.EmbedBatchAsync(
                    batch.Select(b => b.Text).ToArray(), ct);

                var rows = new List<KbChunk>(batch.Length);
                for (var i = 0; i < batch.Length; i++)
                {
                    rows.Add(new KbChunk
                    {
                        DocumentId = doc.Id,
                        KbId = doc.KbId,
                        Seq = seq++,
                        Content = batch[i].Text,
                        // 中文按字符近似 token
                        TokenCount = batch[i].Text.Length,
                        MetadataJson = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            title = batch[i].TitlePath,
                            page = batch[i].PageIndex
                        }),
                        Embedding = vectors[i]
                    });
                }
                store.AddChunks(rows);
                await store.SaveChangesAsync(ct);
            }

            // 6. Excel 台账双轨入库
            if (doc.DocType == DocumentType.Xlsx && doc.KnowledgeBase?.EnableLedger == true
                && parsed.LedgerRows is { Count: > 0 })
            {
                store.AddLedgerRows(parsed.LedgerRows.Select(row =>
                    new KbLedgerRow
                    {
                        KbId = doc.KbId,
                        SourceDocumentId = doc.Id,
                        RowDataJson = System.Text.Json.JsonSerializer.Serialize(row)
                    }));
                await store.SaveChangesAsync(ct);
                logger.LogInformation("台账入库完成 {DocId}：{Rows} 行", doc.Id, parsed.LedgerRows.Count);
            }

            doc.Status = DocumentStatus.Indexed;
            doc.IndexedAt = DateTime.UtcNow;
            doc.ErrorMessage = null;
            await store.SaveChangesAsync(ct);

            logger.LogInformation("文档入库完成 {DocId}：{Chunks} 块", doc.Id, seq);

            // 7. 同名替换收尾：新文档已 Indexed，此时删除旧版本是安全的
            //（它的台账行和分块随之清掉；删除前新文档已完整可用，不存在内容空窗）
            if (doc.ReplacesDocumentId is { } oldId)
            {
                var removed = await store.RemoveReplacedDocumentAsync(oldId, ct);
                doc.ReplacesDocumentId = null;
                await store.SaveChangesAsync(ct);
                logger.LogInformation("替换入库完成 {NewId}：旧文档 {OldId} 已{Result}",
                    doc.Id, oldId, removed ? "删除" : "已不存在（跳过）");
            }

            await queueStore.ReleaseLeaseAsync(doc.Id, owner, CancellationToken.None);
        }
        catch (OperationCanceledException) when (leaseLost)
        {
            // 租约已易主：本实例立刻退出，既不标 Failed 也不清分块，
            // 那份文档已由接管实例负责，不能破坏它的写入。
            logger.LogWarning("文档 {DocId} 租约已丢失（被其他实例接管），本实例放弃写入", doc.Id);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 清掉本次已写入的部分分块：入库是"先清旧、分批写新"，中途失败会残留半套内容，
            // 而 Failed 文档在重试成功前不该有任何内容参与检索。
            // "Failed = 库里没有该文档的分块"由此成为不变量，检索层的状态过滤是第二道保险。
            // 注意：将来若加"已入库文档重新解析"入口，这里不能直接清（会丢可用旧版本），
            // 要改成暂存方案（参照嵌入重建的暂存向量机制）。
            try
            {
                await store.PurgeDerivedAsync(doc.Id, CancellationToken.None);
            }
            catch (Exception purgeEx)
            {
                // 清理失败不改变失败语义：残留由检索层状态过滤兜底，重试成功后也会被清掉
                logger.LogWarning(purgeEx, "文档 {DocId} 失败后清理残留分块失败，重试成功时会再次清理", doc.Id);
            }

            doc.Status = DocumentStatus.Failed;
            doc.ErrorMessage = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            await store.SaveChangesAsync(externalCt);

            // 替换回滚：新文档失败，旧版本恢复可查（ReplacementId 保留——重试成功后仍会删旧）。
            // 若管理员在等待期间手动删了旧版本或改了状态，Restore 按"仅 Disabled 才恢复"尊重现状。
            if (doc.ReplacesDocumentId is { } rolledBackId)
            {
                var restored = await store.RestoreReplacedDocumentAsync(rolledBackId, CancellationToken.None);
                logger.LogWarning("文档 {NewId} 入库失败，被替换的旧文档 {OldId} 已{Result}",
                    doc.Id, rolledBackId, restored ? "恢复" : "无法自动恢复（需人工确认）");
            }

            await queueStore.ReleaseLeaseAsync(doc.Id, owner, CancellationToken.None);
            logger.LogError(ex, "文档入库失败 {DocId}", doc.Id);
            throw;
        }
        finally
        {
            leaseLostCts.Cancel();
            try { await renewTask; }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// 周期性续租；返回 false 表示租约已不属于本实例，触发 onLeaseLost 中止主流程。
    /// 续租异常只记日志不立即放弃——数据库瞬时抖动后还有下一次机会；
    /// 真的过期会被恢复扫描归还，届时下一次 RenewLease 返回 false。
    /// </summary>
    private async Task RenewLoopAsync(
        long documentId, string owner, IngestionLeaseOptions lease,
        Action onLeaseLost, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(lease.RenewInterval);
            while (await timer.WaitForNextTickAsync(ct))
            {
                var ok = await queueStore.RenewLeaseAsync(documentId, owner, lease.LeaseSeconds, ct);
                if (!ok)
                {
                    onLeaseLost();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 主流程结束，正常停止续租
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "文档 {DocId} 续租失败，租约到期后可能被其他实例接管", documentId);
        }
    }

    /// <summary>
    /// OCR 降级：解析文本过少的 PDF（疑似扫描件）调用客户自备 OCR sidecar 补文本。
    /// 未启用或 OCR 失败都维持原解析结果——该文档随后走原有"未提取到有效文本"失败路径。
    /// </summary>
    private async Task<ParsedDocument> TryOcrFallbackAsync(
        ParsedDocument parsed, KbDocument doc, CancellationToken ct)
    {
        try
        {
            var ocrOptions = Parsing.OcrOptions.FromConfiguration(configuration);
            var textChars = parsed.Blocks.Sum(b => b.Text.Length);
            if (!Parsing.OcrGate.ShouldAttempt(ocrOptions, doc.DocType, textChars))
                return parsed;

            logger.LogInformation("文档 {DocId} 解析文本仅 {Chars} 字符，疑似扫描件，尝试 OCR", doc.Id, textChars);
            var text = await ocrClient.ExtractTextAsync(doc.FilePath, ct);
            if (string.IsNullOrWhiteSpace(text))
                return parsed;

            var blocks = new List<ParsedBlock>(parsed.Blocks)
            {
                new("[OCR 识别文本]", text, null)
            };
            return parsed with { Blocks = blocks };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 停机 / 租约丢失的取消要传播给主流程，不能吞掉后"按原始解析结果继续"
            throw;
        }
        catch (Exception ex)
        {
            // OCR 兜底绝不能改变入库主流程的失败语义
            logger.LogWarning(ex, "文档 {DocId} OCR 兜底异常，按原始解析结果继续", doc.Id);
            return parsed;
        }
    }
}
