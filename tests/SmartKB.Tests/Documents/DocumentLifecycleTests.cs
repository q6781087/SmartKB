using HandlerR.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SmartKB.AI.Chunking;
using SmartKB.AI.Embedding;
using SmartKB.AI.Ingestion;
using SmartKB.AI.Parsing;
using SmartKB.Application.Common;
using SmartKB.Application.Features.Documents;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Tests.Ingestion;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.Documents;

/// <summary>
/// 文档生命周期：软下线与恢复。下线的意义是把"临时摘除"和"物理删除"分开——
/// 删了就要重新上传、解析、配授权；下线零成本，合同改版、文档待复核这类场景才敢用。
/// </summary>
public class DocumentLifecycleTests
{
    private static async Task<SmartKbDbContext> SeedAsync(DocumentStatus status)
    {
        var db = TestDb.Create();
        db.AddRange(
            new User { Id = 1, Username = "u1", DisplayName = "张三", PasswordHash = "x" },
            new User { Id = 2, Username = "u2", DisplayName = "李四", PasswordHash = "x" },
            new KnowledgeBase { Id = 10, Name = "库A" },
            new KnowledgeBase { Id = 20, Name = "库B" });
        db.Permissions.Add(new KbPermission { KbId = 10, UserId = 1, Level = PermissionLevel.Manage });
        db.Permissions.Add(new KbPermission { KbId = 20, UserId = 1, Level = PermissionLevel.Manage });
        db.Documents.Add(new KbDocument
        {
            Id = 5,
            KbId = 10,
            FileName = "合同.pdf",
            FilePath = "/tmp/nonexistent-file",
            DocType = DocumentType.Pdf,
            Status = status
        });
        await db.SaveChangesAsync();

        db.Chunks.Add(new KbChunk
        {
            DocumentId = 5, KbId = 10, Seq = 0, Content = "合同内容", TokenCount = 4
        });
        await db.SaveChangesAsync();
        return db;
    }

    // 已入库文档，停用成功，向量保留。
    [Fact]
    public async Task DisableIndexedDocument_PreservesVectors()
    {
        await using var db = await SeedAsync(DocumentStatus.Indexed);
        var ct = TestContext.Current.CancellationToken;
        using var scope = new CqrsTestScope(db: db, userId: 1);

        await scope.Sender.SendAsync(new SetEnabledDocumentCommand(10, 5, Enabled: false), ct);

        var doc = await db.Documents.SingleAsync(ct);
        Assert.Equal(DocumentStatus.Disabled, doc.Status);
        // 下线不动物理数据：恢复零成本的前提
        Assert.Equal(1, await db.Chunks.CountAsync(ct));
    }

    // 已下线文档，恢复成功，状态回到已入库。
    [Fact]
    public async Task RestoreDisabledDocument_ReturnsToIndexedState()
    {
        await using var db = await SeedAsync(DocumentStatus.Disabled);
        var ct = TestContext.Current.CancellationToken;
        using var scope = new CqrsTestScope(db: db, userId: 1);

        await scope.Sender.SendAsync(new SetEnabledDocumentCommand(10, 5, Enabled: true), ct);

        var doc = await db.Documents.SingleAsync(ct);
        Assert.Equal(DocumentStatus.Indexed, doc.Status);
    }

    // 仅已入库可停用，解析中或失败状态被拒。
    [Fact]
    public async Task DisableDocument_RejectsNonIndexedStates()
    {
        await using var db = await SeedAsync(DocumentStatus.Failed);
        var ct = TestContext.Current.CancellationToken;
        using var scope = new CqrsTestScope(db: db, userId: 1);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new SetEnabledDocumentCommand(10, 5, Enabled: false), ct));
        Assert.Contains("仅已入库", ex.Message);

        // 状态没被改
        var doc = await db.Documents.SingleAsync(ct);
        Assert.Equal(DocumentStatus.Failed, doc.Status);
    }

    // 仅已下线可恢复，已入库文档直接恢复被拒。
    [Fact]
    public async Task RestoreDocument_RequiresDisabledState()
    {
        await using var db = await SeedAsync(DocumentStatus.Indexed);
        var ct = TestContext.Current.CancellationToken;
        using var scope = new CqrsTestScope(db: db, userId: 1);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new SetEnabledDocumentCommand(10, 5, Enabled: true), ct));
        Assert.Contains("仅已下线", ex.Message);
    }

    // 跨库停用，被归属校验拒绝。
    [Fact]
    public async Task DisableDocument_RejectsCrossBaseAccess()
    {
        await using var db = await SeedAsync(DocumentStatus.Indexed);
        var ct = TestContext.Current.CancellationToken;
        using var scope = new CqrsTestScope(db: db, userId: 1);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new SetEnabledDocumentCommand(20, 5, Enabled: false), ct));
        Assert.Contains("不属于该知识库", ex.Message);
    }

    // 无管理权限，不能停用。
    [Fact]
    public async Task DisableDocument_RequiresManagementPermission()
    {
        await using var db = await SeedAsync(DocumentStatus.Indexed);
        var ct = TestContext.Current.CancellationToken;
        using var scope = new CqrsTestScope(db: db, userId: 2);

        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await scope.Sender.SendAsync(new SetEnabledDocumentCommand(10, 5, Enabled: false), ct));
    }
}

/// <summary>
/// 入库失败时的残留清理：入库是"先清旧、分批写新"，中途失败会残留半套分块。
/// 不清理的话，Failed 文档的半截内容照样参与检索（检索层状态过滤是第二道保险，
/// 但库里的账要先对——"Failed = 库里没有它的分块"应该是不变量）。
/// </summary>
public class IngestionFailureTests
{
    private static async Task<SmartKbDbContext> SetupDbAsync(long documentId = 5, DocumentStatus status = DocumentStatus.Indexed)
    {
        var db = TestDb.Create();
        db.Add(new KnowledgeBase { Id = 10, Name = "库A", EnableLedger = false });
        db.Documents.Add(new KbDocument
        {
            Id = documentId,
            KbId = 10,
            FileName = "手册.pdf",
            FilePath = "/tmp/whatever",
            DocType = DocumentType.Pdf,
            Status = status
        });
        await db.SaveChangesAsync();
        return db;
    }

    private static DocumentIngestionService CreateService(
        SmartKbDbContext db, StubParser parser, CountingEmbedding embedding)
    {
        var store = new IngestionStore(db);
        return new DocumentIngestionService(
            store,
            new StubDocumentQueueStore(store),
            [parser],
            new TextChunker(),
            embedding,
            new StubOcr(),
            new ConfigurationBuilder().Build(),
            NullLogger<DocumentIngestionService>.Instance);
    }

    // 解析失败，状态 Failed，库中无分块。
    [Fact]
    public async Task ParsingFailure_MarksDocumentFailedAndLeavesNoChunks()
    {
        var db = await SetupDbAsync();
        await using var scope = db;
        var svc = CreateService(db, StubParser.Throws("文件是加密的"), CountingEmbedding.Ok);

        await Assert.ThrowsAsync<NotSupportedException>(() => svc.IngestAsync(5, TestContext.Current.CancellationToken));

        var doc = await db.Documents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(DocumentStatus.Failed, doc.Status);
        Assert.Equal("文件是加密的", doc.ErrorMessage);
        Assert.Equal(0, await db.Chunks.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // 第二批向量化失败后清理第一批已写入的分块。
    [Fact]
    public async Task EmbeddingBatchFailure_RemovesPreviouslySavedChunks()
    {
        // 40 个块 → 两批（每批 32）：第二批失败时第一批已落库，不清理就是半套内容参与检索
        var db = await SetupDbAsync();
        await using var scope = db;
        var parser = StubParser.WithBlocks(Enumerable.Range(0, 40)
            .Select(i => new ParsedBlock($"第{i}章", new string('容', 600), null))
            .ToList());
        var svc = CreateService(db, parser, CountingEmbedding.FailsFromBatch(2));

        await Assert.ThrowsAsync<HttpRequestException>(() => svc.IngestAsync(5, TestContext.Current.CancellationToken));

        var doc = await db.Documents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(DocumentStatus.Failed, doc.Status);
        Assert.Equal(0, await db.Chunks.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // 入库成功，分块落库，状态 Indexed。
    [Fact]
    public async Task SuccessfulIngestion_PersistsChunksAndMarksDocumentIndexed()
    {
        var db = await SetupDbAsync(status: DocumentStatus.Uploaded);
        await using var scope = db;
        var parser = StubParser.WithBlocks(
        [
            new ParsedBlock("第一章", new string('容', 600), null),
            new ParsedBlock("第二章", new string('容', 600), null),
        ]);
        var svc = CreateService(db, parser, CountingEmbedding.Ok);

        await svc.IngestAsync(5, TestContext.Current.CancellationToken);

        var doc = await db.Documents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(DocumentStatus.Indexed, doc.Status);
        Assert.Equal(2, await db.Chunks.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.NotNull(doc.IndexedAt);
    }

    // ---------- 桩 ----------

    internal sealed class StubParser : IDocumentParser
    {
        private readonly List<ParsedBlock>? _blocks;
        private readonly string? _errorMessage;

        private StubParser(List<ParsedBlock>? blocks, string? errorMessage)
        {
            _blocks = blocks;
            _errorMessage = errorMessage;
        }

        public static StubParser WithBlocks(List<ParsedBlock> blocks) => new(blocks, null);
        public static StubParser Throws(string message) => new(null, message);

        public DocumentType DocType => DocumentType.Pdf;

        public Task<ParsedDocument> ParseAsync(string filePath, CancellationToken ct = default)
        {
            if (_errorMessage is not null) throw new NotSupportedException(_errorMessage);
            return Task.FromResult(new ParsedDocument { Blocks = _blocks! });
        }
    }

    internal sealed class CountingEmbedding : IEmbeddingProvider
    {
        private readonly int _failFromBatch;
        private int _calls;

        private CountingEmbedding(int failFromBatch) => _failFromBatch = failFromBatch;

        public static CountingEmbedding Ok { get; } = new(int.MaxValue);
        public static CountingEmbedding FailsFromBatch(int batch) => new(batch);

        public Task<float[][]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) >= _failFromBatch)
                throw new HttpRequestException("向量服务限流");

            return Task.FromResult(texts.Select(_ => new float[] { 0.1f, 0.2f }).ToArray());
        }
    }

    internal sealed class StubOcr : IOcrClient
    {
        public Task<string?> ExtractTextAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult<string?>(string.Empty);
    }
}

/// <summary>
/// 检索 SQL 的状态过滤：两条召回路径必须都带上"只取已入库文档"的条件。
/// 分块表里会有 Failed 文档的残留分块和 Disabled 文档的保留向量，过滤漏一条路，
/// 那条路就是死内容的入口。原生 SQL 没法在 InMemory 上跑，退而求其次锁文本——
/// 改 SQL 的人改漏了，测试直接红。
/// </summary>
public class RetrievalStoreSqlTests
{
    // 向量路与关键词路，都带文档状态过滤。
    [Fact]
    public void Retrieval_FiltersDocumentStatusInVectorAndKeywordQueries()
    {
        Assert.Contains(RetrievalStore.StatusFilterFragment, RetrievalStore.VectorSearchSql);
        Assert.Contains(RetrievalStore.StatusFilterFragment, RetrievalStore.KeywordSearchSqlTemplate);
    }

    // 状态过滤的参数名，两条路一致。
    [Fact]
    public void StatusFilter_UsesSameParameterInBothQueries()
    {
        // 参数名不一致会导致某一路执行时缺参数——文本断言顺带把参数名锁住
        var count = CountOccurrences(RetrievalStore.VectorSearchSql, "@idxStatus")
                  + CountOccurrences(RetrievalStore.KeywordSearchSqlTemplate, "@idxStatus");
        Assert.Equal(2, count);
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }
        return count;
    }
}
