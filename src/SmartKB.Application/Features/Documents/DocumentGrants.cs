using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Application.Features.Documents;

public sealed record GetDocumentGrantsQuery(long KbId, long DocumentId) : IQuery<DocumentGrantsDto>;
public sealed record SetDocumentGrantsCommand(long KbId, long DocumentId, SetDocumentGrantsDto Grants)
    : IRequest<DocumentGrantsDto>;

public sealed class GetDocumentGrantsHandler(
    IDocumentStore documents, IUserStore users, IRoleStore roles, IKbAccessGuard guard)
    : IRequestHandler<GetDocumentGrantsQuery, DocumentGrantsDto>
{
    public async ValueTask<DocumentGrantsDto> HandleAsync(GetDocumentGrantsQuery request, CancellationToken ct)
    {
        var doc = await documents.RequireManagedAsync(guard, request.KbId, request.DocumentId, ct);
        return await documents.ReadGrantsAsync(doc.Id, users, roles, ct);
    }
}

public sealed class SetDocumentGrantsHandler(
    IDocumentStore documents, IUserStore users, IRoleStore roles, IKbAccessGuard guard)
    : IRequestHandler<SetDocumentGrantsCommand, DocumentGrantsDto>
{
    public async ValueTask<DocumentGrantsDto> HandleAsync(SetDocumentGrantsCommand request, CancellationToken ct)
    {
        var (kbId, documentId, dto) = request;
        // 必须先鉴权并确认文档归属，之后才能校验和覆盖白名单。
        await documents.RequireManagedAsync(guard, kbId, documentId, ct);
        var userIds = (dto.UserIds ?? []).Distinct().ToList();
        var roleIds = (dto.RoleIds ?? []).Distinct().ToList();
        if (userIds.Count > 200 || roleIds.Count > 100)
            throw new BusinessRuleException("单个文档最多授权 200 个用户 / 100 个角色");

        // 防 dangling：目标必须真实存在（不做静默忽略，避免管理员以为授权成功）
        var validUsers = await users.ListExistingIdsAsync(userIds, ct);
        if (validUsers.Count != userIds.Count)
            throw new BusinessRuleException("授权用户不存在或已删除");

        var validRoles = await roles.ListExistingIdsAsync(roleIds, ct);
        if (validRoles.Count != roleIds.Count)
            throw new BusinessRuleException("授权角色不存在或已删除");

        var existing = await documents.ListGrantsAsync(documentId, tracking: true, ct: ct);
        documents.RemoveGrants(existing);
        documents.AddGrants(userIds.Select(uid => new KbDocumentGrant
        {
            DocumentId = documentId, UserId = uid, CreatedAt = DateTime.UtcNow
        }));
        documents.AddGrants(roleIds.Select(rid => new KbDocumentGrant
        {
            DocumentId = documentId, RoleId = rid, CreatedAt = DateTime.UtcNow
        }));
        await documents.SaveChangesAsync(ct);
        return await documents.ReadGrantsAsync(documentId, users, roles, ct);
    }
}

internal static class DocumentGrantReads
{
    internal static async Task<DocumentGrantsDto> ReadGrantsAsync(this IDocumentStore documents,
        long documentId, IUserStore users, IRoleStore roles, CancellationToken ct)
    {
        var grants = await documents.ListGrantsAsync(documentId, ct: ct);
        var userOptions = await users.ListGrantOptionsAsync(500, ct);
        var roleOptions = await roles.ListGrantOptionsAsync(ct);

        return new DocumentGrantsDto(
            documentId,
            grants.Where(g => g.UserId.HasValue).Select(g => g.UserId!.Value).Distinct().ToList(),
            grants.Where(g => g.RoleId.HasValue).Select(g => g.RoleId!.Value).Distinct().ToList(),
            userOptions.Select(u => new ToolGrantOptionDto(u.Id, u.DisplayName + "（" + u.Username + "）")).ToList(),
            roleOptions.Select(r => new ToolGrantOptionDto(r.Id, r.Name)).ToList());
    }
}
