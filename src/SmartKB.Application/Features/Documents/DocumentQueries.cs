using HandlerR.Abstractions;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Application.Features.Documents;

public sealed record ListDocumentsQuery(long KbId) : IQuery<List<DocumentDto>>;

public sealed class ListDocumentsHandler(
    IDocumentStore documents, IUserStore users, IKbAccessGuard guard, ICurrentUser currentUser)
    : IRequestHandler<ListDocumentsQuery, List<DocumentDto>>
{
    public async ValueTask<List<DocumentDto>> HandleAsync(ListDocumentsQuery request, CancellationToken ct)
    {
        await guard.AssertReadAsync(request.KbId, ct);
        // 管理员与库管理者可见全部文档，只读用户由 Store 按用户与角色白名单过滤。
        var canManage = await guard.CanManageAsync(request.KbId, ct);
        IReadOnlyCollection<long> roleIds = canManage ? [] : await users.ListRoleIdsAsync(currentUser.UserId, ct);
        var rows = await documents.ListAsync(request.KbId, currentUser.UserId, roleIds, canManage, ct);
        return rows.Select(row => row.Entity.ToDto(row.ChunkCount)).ToList();
    }
}

internal static class DocumentReads
{
    internal static async Task<KbDocument> RequireManagedAsync(this IDocumentStore documents,
        IKbAccessGuard guard, long kbId, long documentId, CancellationToken ct)
    {
        await guard.AssertManageAsync(kbId, ct);
        return await documents.FindOwnedAsync(kbId, documentId, ct)
            ?? throw new BusinessRuleException("文档不存在或不属于该知识库");
    }

    internal static DocumentDto ToDto(this KbDocument d, int chunkCount) =>
        new(d.Id, d.KbId, d.FileName, d.DocType, d.Status,
            d.ErrorMessage, d.CreatedAt, d.IndexedAt, chunkCount);
}
