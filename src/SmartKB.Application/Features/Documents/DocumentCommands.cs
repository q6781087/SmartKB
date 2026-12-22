using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Ingestion;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Services;

namespace SmartKB.Application.Features.Documents;

public sealed record RetryDocumentCommand(long KbId, long DocumentId) : ICommand;
public sealed record DeleteDocumentCommand(long KbId, long DocumentId) : ICommand;
public sealed record SetEnabledDocumentCommand(long KbId, long DocumentId, bool Enabled) : ICommand;

public sealed class RetryDocumentHandler(IDocumentStore documents, IKbAccessGuard guard, IDocumentQueue queue)
    : IRequestHandler<RetryDocumentCommand, Unit>
{
    public async ValueTask<Unit> HandleAsync(RetryDocumentCommand request, CancellationToken ct)
    {
        var doc = await documents.RequireManagedAsync(guard, request.KbId, request.DocumentId, ct);
        if (doc.Status != DocumentStatus.Failed)
            throw new BusinessRuleException("仅失败状态的文档可重试");

        doc.Status = DocumentStatus.Uploaded;
        doc.ErrorMessage = null;
        await documents.SaveChangesAsync(ct);
        await queue.EnqueueAsync(doc.Id);
        return Unit.Value;
    }
}

public sealed class DeleteDocumentHandler(IDocumentStore documents, IKbAccessGuard guard)
    : IRequestHandler<DeleteDocumentCommand, Unit>
{
    public async ValueTask<Unit> HandleAsync(DeleteDocumentCommand request, CancellationToken ct)
    {
        await using var modelLock = await documents.AcquireModelLockAsync(exclusive: true, ct);
        var doc = await documents.RequireManagedAsync(guard, request.KbId, request.DocumentId, ct);

        // DeleteRelatedAsync 直接执行多条 SQL，须与文档删除一起提交，避免取消时仅删除部分关联数据。
        await using var transaction = await documents.BeginTransactionAsync(ct);
        await documents.DeleteRelatedAsync(doc.Id, ct);
        documents.Remove(doc);
        await documents.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);

        DocumentFiles.TryDelete(doc.FilePath);
        return Unit.Value;
    }
}

public sealed class SetEnabledDocumentHandler(IDocumentStore documents, IKbAccessGuard guard)
    : IRequestHandler<SetEnabledDocumentCommand, Unit>
{
    public async ValueTask<Unit> HandleAsync(SetEnabledDocumentCommand request, CancellationToken ct)
    {
        var doc = await documents.RequireManagedAsync(guard, request.KbId, request.DocumentId, ct);

        // 状态校验写明目的：仅 Indexed 可停用——Parsing 中的文档停用了会被
        // 入库流水线盖回 Indexed（状态流转以流水线为准）；Failed 文档本来就不参与检索。
        if (request.Enabled)
        {
            if (doc.Status != DocumentStatus.Disabled)
                throw new BusinessRuleException("仅已下线的文档可恢复");
            doc.Status = DocumentStatus.Indexed;
        }
        else
        {
            if (doc.Status != DocumentStatus.Indexed)
                throw new BusinessRuleException("仅已入库的文档可下线");
            doc.Status = DocumentStatus.Disabled;
        }

        await documents.SaveChangesAsync(ct);
        return Unit.Value;
    }
}

internal static class DocumentFiles
{
    internal static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* 文件占用等情况由磁盘清理兜底 */ }
        catch (UnauthorizedAccessException) { /* 无删除权限时不掩盖原操作结果 */ }
    }
}
