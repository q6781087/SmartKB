using Microsoft.EntityFrameworkCore;
using SmartKB.AI.Chunking;
using SmartKB.AI.Ingestion;
using SmartKB.AI.Parsing;
using SmartKB.Application.Common;
using SmartKB.Application.Features.Documents;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using SmartKB.Tests.Ingestion;

namespace SmartKB.Tests.Documents;

/// <summary>
/// 同名替换（台账增量更新）：上传时旧版本立即下线（查询立刻不可见），
/// 入库成功后自动删旧、失败自动恢复旧版本——替换的每一步都可回退。
/// </summary>
public class DocumentReplaceTests
{
    private static async Task<CqrsTestScope> SetupAsync(params KbDocument[] docs)
    {
        var scope = new CqrsTestScope(userId: 1);
        var db = scope.Db;
        db.Add(new User { Id = 1, Username = "u1", DisplayName = "张三", PasswordHash = "x" });
        db.Add(new KnowledgeBase { Id = 10, Name = "库A" });
        db.Permissions.Add(new KbPermission { KbId = 10, UserId = 1, Level = PermissionLevel.Manage });
        db.Documents.AddRange(docs);
        await db.SaveChangesAsync();
        return scope;
    }

    private static KbDocument Indexed(string fileName, long id, DateTime? indexedAt = null) => new()
    {
        Id = id,
        KbId = 10,
        FileName = fileName,
        FilePath = "/tmp/nonexistent-file",
        DocType = DocumentType.Pdf,
        Status = DocumentStatus.Indexed,
        IndexedAt = indexedAt ?? DateTime.UtcNow
    };

    // 同名已入库，不勾选替换：拒绝并保持现状。
    [Fact]
    public async Task SameNameIndexed_WithoutReplaceFlag_IsRejectedAndKeepsExistingDocument()
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-replace-");
        try
        {
            using var scope = await SetupAsync(Indexed("台账.xlsx", 5));
            var ct = TestContext.Current.CancellationToken;

            using var stream = new MemoryStream([1, 2, 3]);
            var ex = await Assert.ThrowsAsync<BusinessRuleException>(async () =>
                await scope.Sender.SendAsync(new UploadDocumentCommand(10, stream, "台账.xlsx", null), ct));

            Assert.Contains("替换旧版本", ex.Message);
            // 拒绝发生在落盘之前：库与磁盘都没有新东西
            Assert.Equal(1, await scope.Db.Documents.CountAsync(ct));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    // 同名已入库，勾选替换：旧版本立即下线，新文档记录替换关系。
    [Fact]
    public async Task SameNameIndexed_WithReplaceFlag_DisablesOldAndLinksReplacement()
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-replace-");
        try
        {
            using var scope = await SetupAsync(Indexed("台账.xlsx", 5));
            var ct = TestContext.Current.CancellationToken;

            long newId;
            using (var stream = new MemoryStream([1, 2, 3]))
            {
                var dto = await scope.Sender.SendAsync(
                    new UploadDocumentCommand(10, stream, "台账.xlsx", null, Replace: true), ct);
                newId = dto.Id;
            }

            var old = await scope.Db.Documents.SingleAsync(d => d.Id == 5, ct);
            Assert.Equal(DocumentStatus.Disabled, old.Status);

            var fresh = await scope.Db.Documents.SingleAsync(d => d.Id == newId, ct);
            Assert.Equal(DocumentStatus.Uploaded, fresh.Status);
            Assert.Equal(5, fresh.ReplacesDocumentId);
            Assert.Equal([newId], scope.Enqueued);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    // 多个同名已入库：替换被拒，要求先手动清理。
    [Fact]
    public async Task MultipleSameNameIndexed_ReplaceIsRejected()
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-replace-");
        try
        {
            using var scope = await SetupAsync(
                Indexed("台账.xlsx", 5, DateTime.UtcNow.AddDays(-2)),
                Indexed("台账.xlsx", 6, DateTime.UtcNow.AddDays(-1)));
            var ct = TestContext.Current.CancellationToken;

            using var stream = new MemoryStream([1, 2, 3]);
            var ex = await Assert.ThrowsAsync<BusinessRuleException>(async () =>
                await scope.Sender.SendAsync(
                    new UploadDocumentCommand(10, stream, "台账.xlsx", null, Replace: true), ct));

            Assert.Contains("无法确定唯一替换目标", ex.Message);
            // 两个旧版本都没被动过
            Assert.All(await scope.Db.Documents.ToListAsync(ct),
                d => Assert.Equal(DocumentStatus.Indexed, d.Status));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    // 同名但未入库（Disabled/Failed/Uploaded）：不算冲突，正常上传。
    [Theory]
    [InlineData(DocumentStatus.Disabled)]
    [InlineData(DocumentStatus.Failed)]
    [InlineData(DocumentStatus.Uploaded)]
    public async Task SameNameNotIndexed_IsNotAConflict(DocumentStatus status)
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-replace-");
        try
        {
            using var scope = await SetupAsync(new KbDocument
            {
                Id = 5,
                KbId = 10,
                FileName = "台账.xlsx",
                FilePath = "/tmp/nonexistent-file",
                DocType = DocumentType.Pdf,
                Status = status
            });
            var ct = TestContext.Current.CancellationToken;

            long newId;
            using (var stream = new MemoryStream([1, 2, 3]))
            {
                var dto = await scope.Sender.SendAsync(
                    new UploadDocumentCommand(10, stream, "台账.xlsx", null), ct);
                newId = dto.Id;
            }

            var fresh = await scope.Db.Documents.SingleAsync(d => d.Id == newId, ct);
            Assert.Null(fresh.ReplacesDocumentId);
            // 非 Indexed 的同名文档状态不受影响
            Assert.Equal(status,
                (await scope.Db.Documents.SingleAsync(d => d.Id == 5, ct)).Status);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    // 无同名：正常上传，不产生替换关系。
    [Fact]
    public async Task NoNameConflict_UploadsWithoutReplacementLink()
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-replace-");
        try
        {
            using var scope = await SetupAsync();
            var ct = TestContext.Current.CancellationToken;

            long newId;
            using (var stream = new MemoryStream([1, 2, 3]))
            {
                var dto = await scope.Sender.SendAsync(
                    new UploadDocumentCommand(10, stream, "台账.xlsx", null), ct);
                newId = dto.Id;
            }

            var fresh = await scope.Db.Documents.SingleAsync(d => d.Id == newId, ct);
            Assert.Null(fresh.ReplacesDocumentId);
        }
        finally
        {
            temp.Delete(true);
        }
    }
}

/// <summary>
/// 替换在入库流水线的两端：成功删旧（含分块/台账/授权），失败恢复旧版本。
/// 新文档失败时旧版本必须能查——用户在重试期间不能处于"两份都不可用"的状态。
/// </summary>
public class IngestionReplaceTests
{
    private static async Task<SmartKbDbContext> SetupDbAsync(
        long oldId = 5, long newId = 6, DocumentStatus oldStatus = DocumentStatus.Disabled)
    {
        var db = TestDb.Create();
        db.Add(new KnowledgeBase { Id = 10, Name = "库A", EnableLedger = false });
        db.Documents.AddRange(
            new KbDocument
            {
                Id = oldId, KbId = 10, FileName = "台账.xlsx", FilePath = "/tmp/old-file",
                DocType = DocumentType.Xlsx, Status = oldStatus, IndexedAt = DateTime.UtcNow
            },
            new KbDocument
            {
                Id = newId, KbId = 10, FileName = "台账.xlsx", FilePath = "/tmp/new-file",
                DocType = DocumentType.Pdf, Status = DocumentStatus.Uploaded,
                ReplacesDocumentId = oldId
            });
        db.Chunks.Add(new KbChunk
        {
            DocumentId = oldId, KbId = 10, Seq = 0, Content = "旧版内容", TokenCount = 4
        });
        db.LedgerRows.Add(new KbLedgerRow
        {
            Id = 1, KbId = 10, SourceDocumentId = oldId,
            RowDataJson = """{"设备":"泵A"}"""
        });
        db.DocumentGrants.Add(new KbDocumentGrant { DocumentId = oldId, UserId = 2, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return db;
    }

    private static DocumentIngestionService CreateService(
        SmartKbDbContext db, IngestionFailureTests.StubParser parser,
        IngestionFailureTests.CountingEmbedding embedding)
    {
        var store = new IngestionStore(db);
        return new DocumentIngestionService(
            store,
            new StubDocumentQueueStore(store),
            [parser],
            new TextChunker(),
            embedding,
            new IngestionFailureTests.StubOcr(),
            new ConfigurationBuilder().Build(),
            NullLogger<DocumentIngestionService>.Instance);
    }

    private static IngestionFailureTests.StubParser SuccessParser() =>
        IngestionFailureTests.StubParser.WithBlocks(
        [
            new ParsedBlock("第一章", new string('容', 600), null),
            new ParsedBlock("第二章", new string('容', 600), null),
        ]);

    // 替换入库成功：旧文档及其派生数据被删，替换关系清空。
    [Fact]
    public async Task ReplaceIngestionSuccess_DeletesOldDocumentAndDerivedData()
    {
        var db = await SetupDbAsync();
        await using var scope = db;
        var svc = CreateService(db, SuccessParser(), IngestionFailureTests.CountingEmbedding.Ok);

        await svc.IngestAsync(6, TestContext.Current.CancellationToken);

        var ct = TestContext.Current.CancellationToken;
        Assert.Null((await db.Documents.SingleAsync(d => d.Id == 6, ct)).ReplacesDocumentId);
        Assert.Null(await db.Documents.FirstOrDefaultAsync(d => d.Id == 5, ct));
        Assert.Equal(0, await db.Chunks.CountAsync(c => c.DocumentId == 5, ct));
        Assert.Equal(0, await db.LedgerRows.CountAsync(r => r.SourceDocumentId == 5, ct));
        Assert.Equal(0, await db.DocumentGrants.CountAsync(g => g.DocumentId == 5, ct));
        // 新文档自己的分块完好
        Assert.Equal(2, await db.Chunks.CountAsync(c => c.DocumentId == 6, ct));
    }

    // 替换入库失败：新文档 Failed，旧版本自动恢复可查，替换关系保留供重试。
    [Fact]
    public async Task ReplaceIngestionFailure_RestoresOldDocumentForQuery()
    {
        var db = await SetupDbAsync();
        await using var scope = db;
        var svc = CreateService(db, IngestionFailureTests.StubParser.Throws("文件是加密的"),
            IngestionFailureTests.CountingEmbedding.Ok);

        await Assert.ThrowsAsync<NotSupportedException>(
            () => svc.IngestAsync(6, TestContext.Current.CancellationToken));

        var ct = TestContext.Current.CancellationToken;
        var fresh = await db.Documents.SingleAsync(d => d.Id == 6, ct);
        Assert.Equal(DocumentStatus.Failed, fresh.Status);
        Assert.Equal(5, fresh.ReplacesDocumentId); // 重试成功后仍会收尾

        var old = await db.Documents.SingleAsync(d => d.Id == 5, ct);
        Assert.Equal(DocumentStatus.Indexed, old.Status);
        // 旧版本数据原样保留
        Assert.Equal(1, await db.Chunks.CountAsync(c => c.DocumentId == 5, ct));
    }

    // 旧文档已被手动删除：收尾跳过，替换关系照常清空。
    [Fact]
    public async Task OldDocumentManuallyDeleted_FinalizerSkipsAndClearsLink()
    {
        var db = await SetupDbAsync();
        await using var scope = db;
        var old = await db.Documents.SingleAsync(d => d.Id == 5, cancellationToken: TestContext.Current.CancellationToken);
        db.Documents.Remove(old);
        await db.SaveChangesAsync();

        var svc = CreateService(db, SuccessParser(), IngestionFailureTests.CountingEmbedding.Ok);
        await svc.IngestAsync(6, TestContext.Current.CancellationToken);

        var ct = TestContext.Current.CancellationToken;
        var fresh = await db.Documents.SingleAsync(d => d.Id == 6, ct);
        Assert.Equal(DocumentStatus.Indexed, fresh.Status);
        Assert.Null(fresh.ReplacesDocumentId);
    }

    // 旧文档被管理员手动恢复为 Indexed：失败回滚不再改它。
    [Fact]
    public async Task OldDocumentManuallyRestored_RollbackDoesNotTouchIt()
    {
        // 替换期间管理员手动把旧版本恢复（仅 Disabled 才会被回滚触碰）：
        // 回滚语义是"尊重现状"，不能把管理员刚做的操作盖掉
        var db = await SetupDbAsync(oldStatus: DocumentStatus.Indexed);
        await using var scope = db;
        var svc = CreateService(db, IngestionFailureTests.StubParser.Throws("文件是加密的"),
            IngestionFailureTests.CountingEmbedding.Ok);

        await Assert.ThrowsAsync<NotSupportedException>(
            () => svc.IngestAsync(6, TestContext.Current.CancellationToken));

        var old = await db.Documents.SingleAsync(
            d => d.Id == 5, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(DocumentStatus.Indexed, old.Status);
    }
}
