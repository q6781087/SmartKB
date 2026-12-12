using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;
using SmartKB.Domain.Entities;

namespace SmartKB.Application.Services;

public interface IPermissionService
{
    Task GrantAsync(GrantPermissionRequest request);
    Task RevokeAsync(long permissionId);
    Task<List<PermissionDto>> GetKbPermissionsAsync(long kbId);

    /// <summary>
    /// 用户可访问的知识库 ID 集合。
    /// 返回 null 表示管理员（不过滤）——这是 RAG 检索强制权限过滤的核心入口。
    /// </summary>
    Task<List<long>?> GetAccessibleKbIdsAsync(long userId);
}

/// <summary>
/// 知识库授权：用户或角色二选一授予 Read/Manage。
/// 写操作全部先断言目标库的 Manage 权限，堵住"给自己授权到无权库"这条绕过路径。
/// </summary>
public class PermissionService(
    IKnowledgeBaseStore kbs,
    IPermissionStore permissions,
    IUserStore users,
    IRoleStore roles,
    IKbAccessGuard guard) : IPermissionService
{
    public async Task GrantAsync(GrantPermissionRequest request)
    {
        // 关键：必须先对目标库有 Manage 权限，否则可自我授权击穿检索侧的权限过滤
        await guard.AssertManageAsync(request.KbId);

        if (request.UserId is null && request.RoleId is null)
            throw new BusinessRuleException("必须指定授权用户或角色");

        if (!await kbs.ExistsAsync(request.KbId))
            throw new BusinessRuleException("知识库不存在");

        if (request.UserId is not null && await users.FindAsync(request.UserId.Value) is null)
            throw new BusinessRuleException("被授权用户不存在");

        if (request.RoleId is not null && await roles.FindAsync(request.RoleId.Value) is null)
            throw new BusinessRuleException("被授权角色不存在");

        if (await permissions.AnyAsync(request.KbId, request.UserId, request.RoleId))
            throw new BusinessRuleException("该授权已存在，请勿重复授予");

        permissions.Add(new KbPermission
        {
            KbId = request.KbId,
            UserId = request.UserId,
            RoleId = request.RoleId,
            Level = request.Level
        });
        await permissions.SaveChangesAsync();
    }

    public async Task RevokeAsync(long permissionId)
    {
        var p = await permissions.FindAsync(permissionId)
            ?? throw new BusinessRuleException("授权记录不存在");

        await guard.AssertManageAsync(p.KbId);

        permissions.Remove(p);
        await permissions.SaveChangesAsync();
    }

    public async Task<List<PermissionDto>> GetKbPermissionsAsync(long kbId)
    {
        await guard.AssertManageAsync(kbId);

        return (await permissions.ListByKbAsync(kbId))
            .Select(p => new PermissionDto(
                p.Id, p.KbId, p.UserId,
                p.User != null ? p.User.DisplayName : null,
                p.RoleId, p.Role != null ? p.Role.Name : null,
                p.Level))
            .ToList();
    }

    public async Task<List<long>?> GetAccessibleKbIdsAsync(long userId)
    {
        var user = await users.FindWithRolesAsync(userId, tracking: false)
            ?? throw new BusinessRuleException("用户不存在");

        if (user.IsSystemAdmin()) return null; // admin 角色（或兼容列）不过滤

        var roleIds = user.Roles.Select(r => r.Id).ToList();
        return await permissions.ListAccessibleKbIdsAsync(userId, roleIds);
    }
}
