using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Persistence;
using SmartKB.Abstractions.Tools;
using SmartKB.Application.Dtos;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Application.Features.AgentTools;

public sealed record GetAgentToolGrantsQuery(long Id) : IQuery<AgentToolGrantsDto>;
public sealed record SetAgentToolGrantsCommand(long Id, SetToolGrantsDto Grants) : IRequest<AgentToolGrantsDto>;

public sealed class GetAgentToolGrantsHandler(IAgentToolStore tools, IUserStore users, IRoleStore roles)
    : IRequestHandler<GetAgentToolGrantsQuery, AgentToolGrantsDto>
{
    public async ValueTask<AgentToolGrantsDto> HandleAsync(GetAgentToolGrantsQuery request, CancellationToken ct)
    {
        await tools.RequireAsync(request.Id, ct);
        return await tools.ReadGrantsAsync(request.Id, users, roles, ct);
    }
}

public sealed class SetAgentToolGrantsHandler(
    IAgentToolStore tools, IUserStore users, IRoleStore roles, IAgentToolCacheInvalidator registry)
    : IRequestHandler<SetAgentToolGrantsCommand, AgentToolGrantsDto>
{
    public async ValueTask<AgentToolGrantsDto> HandleAsync(SetAgentToolGrantsCommand request, CancellationToken ct)
    {
        var (id, dto) = request;
        await tools.RequireAsync(id, ct);
        var userIds = (dto.UserIds ?? []).Distinct().ToList();
        var roleIds = (dto.RoleIds ?? []).Distinct().ToList();
        if (userIds.Count > 200 || roleIds.Count > 100)
            throw new BusinessRuleException("单个工具最多授权 200 个用户 / 100 个角色");

        // 防 dangling：目标必须真实存在（不做静默忽略，避免管理员以为授权成功）
        var validUsers = await users.ListExistingIdsAsync(userIds, ct);
        if (validUsers.Count != userIds.Count)
            throw new BusinessRuleException("授权用户不存在或已删除");

        var validRoles = await roles.ListExistingIdsAsync(roleIds, ct);
        if (validRoles.Count != roleIds.Count)
            throw new BusinessRuleException("授权角色不存在或已删除");

        var existing = await tools.ListGrantsAsync(id, tracking: true, ct: ct);
        tools.RemoveGrants(existing);
        tools.AddGrants(userIds.Select(uid => new AgentToolGrant
        {
            ToolId = id, UserId = uid, CreatedAt = DateTime.UtcNow
        }));
        tools.AddGrants(roleIds.Select(rid => new AgentToolGrant
        {
            ToolId = id, RoleId = rid, CreatedAt = DateTime.UtcNow
        }));
        await tools.SaveAndInvalidateAsync(registry, ct);
        return await tools.ReadGrantsAsync(id, users, roles, ct);
    }
}

internal static class AgentToolGrantReads
{
    internal static async Task<AgentToolGrantsDto> ReadGrantsAsync(this IAgentToolStore tools,
        long id, IUserStore users, IRoleStore roles, CancellationToken ct)
    {
        var grants = await tools.ListGrantsAsync(id, ct: ct);
        var userOptions = await users.ListGrantOptionsAsync(500, ct);
        var roleOptions = await roles.ListGrantOptionsAsync(ct);

        return new AgentToolGrantsDto(
            id,
            grants.Where(g => g.UserId.HasValue).Select(g => g.UserId!.Value).Distinct().ToList(),
            grants.Where(g => g.RoleId.HasValue).Select(g => g.RoleId!.Value).Distinct().ToList(),
            userOptions.Select(u => new ToolGrantOptionDto(u.Id, u.DisplayName + "（" + u.Username + "）")).ToList(),
            roleOptions.Select(r => new ToolGrantOptionDto(r.Id, r.Name)).ToList());
    }
}
