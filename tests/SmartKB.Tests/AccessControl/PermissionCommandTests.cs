using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Application.Common;
using SmartKB.Application.Features.KnowledgeBases;
using SmartKB.Application.Features.Permissions;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.AccessControl;

public class PermissionCommandTests
{
    private static async Task<CqrsTestScope> SetupAsync()
    {
        var scope = new CqrsTestScope(userId: 1);
        var role = new Role { Id = 8, Name = "运维" };
        scope.Db.AddRange(
            new User { Id = 1, Username = "manager", Roles = [role] },
            new User { Id = 2, Username = "reader", DisplayName = "读者" },
            new User { Id = 3, Username = "other" },
            new KnowledgeBase { Id = 10, Name = "直接管理" },
            new KnowledgeBase { Id = 20, Name = "角色管理" },
            new KnowledgeBase { Id = 30, Name = "只读" },
            new KnowledgeBase { Id = 40, Name = "无权限" });
        scope.Db.Permissions.AddRange(
            new KbPermission { Id = 101, KbId = 10, UserId = 1, Level = PermissionLevel.Manage },
            new KbPermission { Id = 102, KbId = 20, RoleId = 8, Level = PermissionLevel.Manage },
            new KbPermission { Id = 103, KbId = 30, UserId = 1, Level = PermissionLevel.Read },
            new KbPermission { Id = 104, KbId = 40, UserId = 3, Level = PermissionLevel.Manage });
        await scope.Db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return scope;
    }

    // 只读或未授权用户不能修改权限、自行授权、查看授权或跨库撤权。
    [Theory]
    [InlineData(30, 103)]
    [InlineData(40, 104)]
    public async Task InsufficientPermissions_BlockGrantManagementAndCrossBaseRevocation(long kbId, long permissionId)
    {
        using var scope = await SetupAsync();
        var ct = TestContext.Current.CancellationToken;
        var sender = scope.Sender;
        // 非法 schema 和不存在的授权目标也必须先返回禁止访问。
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new UpdateKnowledgeBaseCommand(kbId, new("改名", null, "[", false)), ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new GrantPermissionCommand(new(kbId, 1, null, PermissionLevel.Manage)), ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new GrantPermissionCommand(new(kbId, 999, null, PermissionLevel.Read)), ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new ListKbPermissionsQuery(kbId), ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new RevokePermissionCommand(permissionId), ct));
        Assert.Equal(4, await scope.Db.Permissions.CountAsync(ct));
        Assert.False(scope.Db.ChangeTracker.HasChanges());
    }

    // 直接授权与角色授权取并集，撤销后管理权和检索范围同步变化。
    [Fact]
    public async Task CombinedGrants_UpdateManagementAndRetrievalAccessOnRevocation()
    {
        using var scope = await SetupAsync();
        var sender = scope.Sender;
        var ct = TestContext.Current.CancellationToken;
        var accessible = new GetAccessibleKbIdsQuery(1);
        Assert.Empty((await sender.SendAsync(new GetAccessibleKbIdsQuery(2), ct))!);
        Assert.Equal([10L, 20L, 30L], (await sender.SendAsync(accessible, ct))!.Order());
        Assert.Equal([10L, 20L, 30L], (await sender.SendAsync(new ListKnowledgeBasesQuery(), ct)).Select(k => k.Id).Order());

        await sender.SendAsync(new GrantPermissionCommand(new(20, 1, null, PermissionLevel.Read)), ct);
        var grants = await sender.SendAsync(new ListKbPermissionsQuery(20), ct);
        Assert.Contains(grants, g => g.RoleName == "运维" && g.Level == PermissionLevel.Manage);
        Assert.Equal(2, grants.Count);
        Assert.Equal([10L, 20L, 30L], (await sender.SendAsync(accessible, ct))!.Order());

        await sender.SendAsync(new RevokePermissionCommand(102), ct);
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new ListKbPermissionsQuery(20), ct));
        Assert.Contains(20L, (await sender.SendAsync(accessible, ct))!);
        using var admin = new CqrsTestScope(db: scope.Db, isAdmin: true);
        var direct = grants.Single(g => g.UserId == 1);
        await admin.Sender.SendAsync(new RevokePermissionCommand(direct.Id), ct);
        Assert.DoesNotContain(20L, (await sender.SendAsync(accessible, ct))!);
        Assert.Equal(4, (await admin.Sender.SendAsync(new ListKnowledgeBasesQuery(), ct)).Count);
    }

    // 非法或重复授权不能写入。
    [Theory]
    [InlineData(null, null, 1)]
    [InlineData(2L, 8L, 1)]
    [InlineData(2L, null, 0)]
    [InlineData(2L, null, 3)]
    [InlineData(999L, null, 1)]
    [InlineData(null, 999L, 1)]
    [InlineData(1L, null, 1)]
    public async Task Grant_RejectsInvalidAndDuplicatePermissions(long? user, long? role, int level)
    {
        using var scope = await SetupAsync();
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new GrantPermissionCommand(new(10, user, role, (PermissionLevel)level)), ct));
        Assert.Equal(4, await scope.Db.Permissions.CountAsync(ct));
        Assert.False(scope.Db.ChangeTracker.HasChanges());
    }
}
