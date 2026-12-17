using HandlerR.Abstractions;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Features.KnowledgeBases;

public sealed record ListKnowledgeBasesQuery : IQuery<List<KnowledgeBaseDto>>;

public sealed class ListKnowledgeBasesHandler(IKnowledgeBaseStore kbs, IUserStore users, ICurrentUser currentUser)
    : IRequestHandler<ListKnowledgeBasesQuery, List<KnowledgeBaseDto>>
{
    public async ValueTask<List<KnowledgeBaseDto>> HandleAsync(ListKnowledgeBasesQuery request, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var isAdmin = currentUser.IsAdmin;
        IReadOnlyCollection<long> roleIds = isAdmin ? [] : await users.ListRoleIdsAsync(userId, ct);
        var rows = await kbs.ListAsync(userId, roleIds, isAdmin, ct);
        return rows.Select(row => row.Entity.ToDto(row.DocumentCount)).ToList();
    }
}

internal static class KnowledgeBaseMapping
{
    internal static KnowledgeBaseDto ToDto(this KnowledgeBase kb, int documentCount) =>
        new(kb.Id, kb.Name, kb.Description, kb.FieldSchemaJson, kb.EnableLedger, kb.CreatedAt, documentCount);
}
