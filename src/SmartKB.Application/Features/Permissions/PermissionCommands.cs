using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Application.Features.Permissions;

public sealed record GrantPermissionCommand(GrantPermissionRequest Input) : ICommand;
public sealed record RevokePermissionCommand(long PermissionId) : ICommand;

public sealed class GrantPermissionHandler(IKnowledgeBaseStore kbs, IPermissionStore permissions,
    IUserStore users, IRoleStore roles, IKbAccessGuard guard) : IRequestHandler<GrantPermissionCommand, Unit>
{
    public async ValueTask<Unit> HandleAsync(GrantPermissionCommand request, CancellationToken ct)
    {
        var (kbId, userId, roleId, level) = request.Input;
        // 同库授权串行化，避免两个请求都通过查重。授权对象存在性只能在鉴权后查询。
        await using var tx = await kbs.BeginWriteAsync(kbId, ct);
        await guard.AssertManageAsync(kbId, ct);
        if (userId is null && roleId is null)
            throw new BusinessRuleException("必须指定授权用户或角色");
        if (userId is not null && roleId is not null)
            throw new BusinessRuleException("用户和角色只能二选一");
        if (level is not (PermissionLevel.Read or PermissionLevel.Manage))
            throw new BusinessRuleException("授权级别须为只读或可管理");
        if (!await kbs.ExistsAsync(kbId, ct))
            throw new BusinessRuleException("知识库不存在");
        if (userId is long uid && await users.FindAsync(uid, ct) is null)
            throw new BusinessRuleException("被授权用户不存在");
        if (roleId is long rid && await roles.FindAsync(rid, ct) is null)
            throw new BusinessRuleException("被授权角色不存在");
        if (await permissions.AnyAsync(kbId, userId, roleId, ct))
            throw new BusinessRuleException("该授权已存在，请勿重复授予");

        permissions.Add(new KbPermission { KbId = kbId, UserId = userId, RoleId = roleId, Level = level });
        await permissions.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Unit.Value;
    }
}

public sealed class RevokePermissionHandler(IKnowledgeBaseStore kbs, IPermissionStore permissions, IKbAccessGuard guard)
    : IRequestHandler<RevokePermissionCommand, Unit>
{
    public async ValueTask<Unit> HandleAsync(RevokePermissionCommand request, CancellationToken ct)
    {
        // 只信任授权记录的实际归属。等待锁期间其他请求可能已经回收了该授权。
        var kbId = await permissions.FindKbIdAsync(request.PermissionId, ct)
            ?? throw new BusinessRuleException("授权记录不存在");
        await using var tx = await kbs.BeginWriteAsync(kbId, ct);
        await guard.AssertManageAsync(kbId, ct);
        var grant = await permissions.FindOwnedAsync(kbId, request.PermissionId, ct)
            ?? throw new BusinessRuleException("授权记录不存在");

        permissions.Remove(grant);
        await permissions.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Unit.Value;
    }
}
