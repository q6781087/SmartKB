using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Application.Common;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.AccessControl;

/// <summary>对象级授权守卫：Read 不能升级为 Manage，无授权一律拒绝，管理员短路</summary>
public class KbAccessGuardTests
{
    private static async Task<(SmartKbDbContext Db, KbAccessGuard Guard)> SetupAsync(bool isAdmin = false)
    {
        var db = TestDb.Create();
        db.AddRange(
            new User { Id = 1, Username = "u1", DisplayName = "张三", PasswordHash = "x" },
            new KnowledgeBase { Id = 10, Name = "只读库" },
            new KnowledgeBase { Id = 20, Name = "可管库" },
            new KnowledgeBase { Id = 30, Name = "无权库" });
        db.Permissions.AddRange(
            new KbPermission { KbId = 10, UserId = 1, Level = PermissionLevel.Read },
            new KbPermission { KbId = 20, UserId = 1, Level = PermissionLevel.Manage });
        await db.SaveChangesAsync();
        return (db, new KbAccessGuard(new UserStore(db), new PermissionStore(db), new FakeCurrentUser(1, isAdmin)));
    }

    // 只有 Read 权限时不能执行管理操作。
    [Fact]
    public async Task ReadPermission_DeniesManagement()
    {
        var (db, guard) = await SetupAsync();
        await using var scope = db;

        var ex = await Assert.ThrowsAsync<ForbiddenException>(() => guard.AssertManageAsync(10, TestContext.Current.CancellationToken));
        Assert.Contains("无权管理", ex.Message);
    }

    // Manage 权限同时允许读取和管理。
    [Fact]
    public async Task ManagePermission_AllowsReadingAndManagement()
    {
        var (db, guard) = await SetupAsync();
        await using var scope = db;

        await guard.AssertManageAsync(20, TestContext.Current.CancellationToken);
        await guard.AssertReadAsync(20, TestContext.Current.CancellationToken); // Manage 隐含 Read
        await guard.AssertReadAsync(10, TestContext.Current.CancellationToken);
    }

    // 没有授权时，知识库的读写请求均被拒绝。
    [Fact]
    public async Task MissingGrant_DeniesReadingAndManagement()
    {
        var (db, guard) = await SetupAsync();
        await using var scope = db;

        await Assert.ThrowsAsync<ForbiddenException>(() => guard.AssertManageAsync(30, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ForbiddenException>(() => guard.AssertReadAsync(30, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ForbiddenException>(() => guard.AssertReadAsync(999, TestContext.Current.CancellationToken));
    }

    // 管理员无需额外的知识库授权。
    [Fact]
    public async Task Admin_BypassesPermissionChecks()
    {
        var (db, guard) = await SetupAsync(isAdmin: true);
        await using var scope = db;

        await guard.AssertManageAsync(30, TestContext.Current.CancellationToken);
        await guard.AssertReadAsync(30, TestContext.Current.CancellationToken);
        guard.AssertAdmin();
    }

    // 非管理员调用 AssertAdmin 时被拒绝。
    [Fact]
    public void AssertAdmin_RejectsNonAdmin()
    {
        using var db = TestDb.Create();
        var guard = new KbAccessGuard(new UserStore(db), new PermissionStore(db), new FakeCurrentUser(1));

        Assert.Throws<ForbiddenException>(() => guard.AssertAdmin());
    }

    // 通过角色获得的授权同样生效。
    [Fact]
    public async Task RoleGrant_ConfersKnowledgeBaseAccess()
    {
        await using var db = TestDb.Create();
        var role = new Role { Id = 7, Name = "销售部" };
        var user = new User { Id = 2, Username = "u2", DisplayName = "李四", PasswordHash = "x" };
        user.Roles.Add(role);
        db.AddRange(user, role, new KnowledgeBase { Id = 40, Name = "销售库" });
        db.Permissions.Add(new KbPermission
        {
            KbId = 40, RoleId = 7, Level = PermissionLevel.Manage
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var guard = new KbAccessGuard(new UserStore(db), new PermissionStore(db), new FakeCurrentUser(2));
        await guard.AssertManageAsync(40, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ForbiddenException>(() => guard.AssertManageAsync(10, TestContext.Current.CancellationToken));
    }
}
