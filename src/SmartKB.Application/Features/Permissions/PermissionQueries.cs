using HandlerR.Abstractions;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Application.Features.Permissions;

public sealed record ListKbPermissionsQuery(long KbId) : IQuery<List<PermissionDto>>;

/// <summary>仅由已认证的聊天或网关身份发起。管理员返回 null，普通用户无授权返回空列表。</summary>
public sealed record GetAccessibleKbIdsQuery(long UserId) : IQuery<List<long>?>;

public sealed class ListKbPermissionsHandler(IPermissionStore permissions, IKbAccessGuard guard)
    : IRequestHandler<ListKbPermissionsQuery, List<PermissionDto>>
{
    public async ValueTask<List<PermissionDto>> HandleAsync(ListKbPermissionsQuery request, CancellationToken ct)
    {
        await guard.AssertManageAsync(request.KbId, ct);
        var rows = await permissions.ListByKbAsync(request.KbId, ct);
        return rows.Select(p => new PermissionDto(p.Id, p.KbId, p.UserId, p.User?.DisplayName,
            p.RoleId, p.Role?.Name, p.Level)).ToList();
    }
}

public sealed class GetAccessibleKbIdsHandler(IUserStore users, IPermissionStore permissions)
    : IRequestHandler<GetAccessibleKbIdsQuery, List<long>?>
{
    public async ValueTask<List<long>?> HandleAsync(GetAccessibleKbIdsQuery request, CancellationToken ct)
    {
        var user = await users.FindWithRolesAsync(request.UserId, tracking: false, ct)
            ?? throw new BusinessRuleException("用户不存在");
        if (user.IsSystemAdmin()) return null;

        var roleIds = user.Roles.Select(role => role.Id).ToList();
        return await permissions.ListAccessibleKbIdsAsync(user.Id, roleIds, ct);
    }
}
