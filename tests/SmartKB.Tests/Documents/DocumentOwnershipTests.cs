using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Application.Common;
using SmartKB.Application.Features.Documents;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.Documents;

/// <summary>文档归属绑定：documentId 必须属于 kbId，且写操作必须有 Manage 权限</summary>
public class DocumentOwnershipTests
{
    private static async Task<CqrsTestScope> SetupAsync(long userId = 1, string? storagePath = null)
    {
        var scope = new CqrsTestScope(userId: userId, storagePath: storagePath);
        var db = scope.Db;
        db.AddRange(
            new User { Id = 1, Username = "u1", DisplayName = "张三", PasswordHash = "x" },
            new User { Id = 2, Username = "u2", DisplayName = "李四", PasswordHash = "x" },
            new KnowledgeBase { Id = 10, Name = "库A" },
            new KnowledgeBase { Id = 20, Name = "库B" });
        db.Permissions.AddRange(
            new KbPermission { KbId = 10, UserId = 1, Level = PermissionLevel.Manage },
            new KbPermission { KbId = 20, UserId = 1, Level = PermissionLevel.Manage });
        db.Documents.Add(new KbDocument
        {
            Id = 5,
            KbId = 10,
            FileName = "合同.pdf",
            FilePath = "/tmp/nonexistent-file",
            DocType = DocumentType.Pdf,
            Status = DocumentStatus.Failed,
            ErrorMessage = "解析失败"
        });
        await db.SaveChangesAsync();

        return scope;
    }

    // 跨知识库删除，被归属校验拒绝，文档仍在。
    [Fact]
    public async Task CrossBaseDelete_RejectsRequestAndPreservesDocument()
    {
        using var scope = await SetupAsync();
        var ct = TestContext.Current.CancellationToken;

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new DeleteDocumentCommand(20, 5), ct));
        Assert.Contains("不属于该知识库", ex.Message);
        Assert.Equal(1, await scope.Db.Documents.CountAsync(ct));
    }

    // 跨知识库重试，被归属校验拒绝，状态不变。
    [Fact]
    public async Task CrossBaseRetry_RejectsRequestAndPreservesStatus()
    {
        using var scope = await SetupAsync();
        var ct = TestContext.Current.CancellationToken;

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new RetryDocumentCommand(20, 5), ct));
        Assert.Contains("不属于该知识库", ex.Message);
        Assert.Equal(DocumentStatus.Failed,
            (await scope.Db.Documents.SingleAsync(ct)).Status);
        Assert.Empty(scope.Enqueued);
    }

    // 失败文档仅可重试一次并清空错误。
    [Fact]
    public async Task FailedDocument_AllowsOneRetryAndClearsError()
    {
        using var scope = await SetupAsync();
        var ct = TestContext.Current.CancellationToken;
        var retry = new RetryDocumentCommand(10, 5);
        await scope.Sender.SendAsync(retry, ct);
        var saved = await scope.Db.Documents.AsNoTracking().SingleAsync(ct);
        Assert.Equal(DocumentStatus.Uploaded, saved.Status);
        Assert.Null(saved.ErrorMessage);
        await Assert.ThrowsAsync<BusinessRuleException>(async () => await scope.Sender.SendAsync(retry, ct));
        Assert.Equal([5L], scope.Enqueued);
    }

    // 上传保留元数据并按当前用户建档入队。
    [Fact]
    public async Task Upload_PreservesMetadataAndQueuesDocumentForCurrentUser()
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-upload-");
        try
        {
            using var scope = await SetupAsync(storagePath: temp.FullName);
            var ct = TestContext.Current.CancellationToken;
            using var stream = new MemoryStream([1, 2, 3]);
            var command = new UploadDocumentCommand(10, stream, "说明.MD", """{"year":2026}""");
            var result = await scope.Sender.SendAsync(command, ct);
            Assert.Equal(DocumentType.Md, result.DocType);
            Assert.Equal(DocumentStatus.Uploaded, result.Status);
            var saved = await scope.Db.Documents.AsNoTracking().SingleAsync(d => d.Id == result.Id, ct);
            Assert.Equal(1, saved.UploadedBy);
            Assert.Equal(command.MetadataJson, saved.MetadataJson);
            Assert.Equal(stream.ToArray(), await File.ReadAllBytesAsync(saved.FilePath, ct));
            Assert.Equal([result.Id], scope.Enqueued);

            await Assert.ThrowsAsync<BusinessRuleException>(async () =>
                await scope.Sender.SendAsync(command with { FileName = "说明.zip" }, ct));
            Assert.Single(scope.Enqueued);
            Assert.Single(temp.EnumerateFiles("*", SearchOption.AllDirectories));
        }
        finally { temp.Delete(recursive: true); }
    }

    // 文件复制期间撤销管理权，建档前重新鉴权并清理文件。
    [Fact]
    public async Task Upload_RechecksRevokedAccessAfterCopyAndRemovesFile()
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-revoke-");
        try
        {
            using var scope = await SetupAsync(storagePath: temp.FullName);
            var ct = TestContext.Current.CancellationToken;
            using var stream = new AfterCopyStream(async () =>
            {
                var grant = await scope.Db.Permissions.SingleAsync(p => p.KbId == 10, ct);
                scope.Db.Permissions.Remove(grant);
                await scope.Db.SaveChangesAsync(ct);
            });
            await Assert.ThrowsAsync<ForbiddenException>(async () =>
                await scope.Sender.SendAsync(new UploadDocumentCommand(10, stream, "doc.txt", null), ct));
            Assert.Empty(temp.EnumerateFiles("*", SearchOption.AllDirectories));
            Assert.Empty(scope.Enqueued);
            Assert.Equal(1, await scope.Db.Documents.CountAsync(ct));
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class AfterCopyStream(Func<Task> afterCopy) : MemoryStream([1, 2, 3])
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
            await afterCopy();
        }
    }

    // 上传中断不保留半个文件也不入队。
    [Fact]
    public async Task InterruptedUpload_LeavesNoPartialFileOrQueueEntry()
    {
        var temp = Directory.CreateTempSubdirectory("smartkb-interrupted-");
        try
        {
            using var scope = await SetupAsync(storagePath: temp.FullName);
            var ct = TestContext.Current.CancellationToken;
            using var stream = new InterruptedStream();
            await Assert.ThrowsAsync<IOException>(async () =>
                await scope.Sender.SendAsync(new UploadDocumentCommand(10, stream, "a.txt", null), ct));
            Assert.Empty(temp.EnumerateFiles("*", SearchOption.AllDirectories));
            Assert.Empty(scope.Enqueued);
            Assert.Equal(1, await scope.Db.Documents.CountAsync(ct));
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class InterruptedStream : MemoryStream
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            destination.WriteByte(1);
            throw new IOException("模拟上传中断");
        }
    }

    // 无管理权限的用户，不能上传文档。
    [Fact]
    public async Task Upload_RequiresManagementPermission()
    {
        using var scope = await SetupAsync(userId: 2);
        var ct = TestContext.Current.CancellationToken;

        using var stream = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await scope.Sender.SendAsync(new UploadDocumentCommand(10, stream, "a.pdf", null), ct));
        Assert.Equal(1, await scope.Db.Documents.CountAsync(ct));
    }

    // 无授权用户，不能枚举知识库文档列表。
    [Fact]
    public async Task DocumentList_RejectsUsersWithoutAccess()
    {
        using var scope = await SetupAsync(userId: 2);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await scope.Sender.SendAsync(new ListDocumentsQuery(10), ct));
    }
}
