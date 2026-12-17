using SmartKB.Abstractions.Domain.Entities;
using SmartKB.AI.Tools;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.AgentTools;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.AgentTools;

/// <summary>工具调用白名单：运行时过滤、角色继承、管理员短路、缓存失效与管理闭环</summary>
public class AgentToolGrantTests
{
    private static AgentToolUpsertDto Dto(string name) => new(
        name, "显示名", "按条件查询业务系统", "GET",
        "https://erp.internal/api/ping", null, "[]",
        null, null, null, null, 8, 4000, true, 0);

    private static (long A, long B, long C, long RoleId) SeedPrincipals(SmartKbDbContext db)
    {
        var role = new Role { Name = "ops" };
        var a = new User { Username = "a", DisplayName = "用户A", PasswordHash = "x" };
        var b = new User { Username = "b", DisplayName = "用户B", PasswordHash = "x" };
        var c = new User
        {
            Username = "c", DisplayName = "用户C", PasswordHash = "x",
            Roles = new List<Role> { role }
        };
        db.AddRange(a, b, c, role);
        db.SaveChanges();
        return (a.Id, b.Id, c.Id, role.Id);
    }

    [Fact]
    public async Task 未设限工具公开_设限工具仅用户白名单可见_管理员不受限()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var p = SeedPrincipals(scope.Db);
        await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("open_tool")), ct);
        var limited = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("limited_tool")), ct);

        await scope.Sender.SendAsync(new SetAgentToolGrantsCommand(limited.Id, new SetToolGrantsDto([p.A], [])), ct);

        var forB = await scope.Registry.GetEnabledForAsync(new ToolCaller(p.B, false), ct);
        Assert.Single(forB);
        Assert.Equal("open_tool", forB[0].Name);

        var forA = await scope.Registry.GetEnabledForAsync(new ToolCaller(p.A, false), ct);
        Assert.Equal(2, forA.Count);

        var forAdmin = await scope.Registry.GetEnabledForAsync(new ToolCaller(999999, true), ct);
        Assert.Equal(2, forAdmin.Count);
    }

    [Fact]
    public async Task 角色白名单对用户所属角色生效()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var p = SeedPrincipals(scope.Db);
        await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("open_tool")), ct);
        var limited = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("limited_tool")), ct);
        await scope.Sender.SendAsync(new SetAgentToolGrantsCommand(limited.Id, new SetToolGrantsDto([], [p.RoleId])), ct);

        var forC = await scope.Registry.GetEnabledForAsync(new ToolCaller(p.C, false), ct);
        Assert.Equal(2, forC.Count);

        var forB = await scope.Registry.GetEnabledForAsync(new ToolCaller(p.B, false), ct);
        Assert.Single(forB);
    }

    [Fact]
    public async Task 授权变更立即失效注册表缓存()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var p = SeedPrincipals(scope.Db);
        await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("open_tool")), ct);
        var limited = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("limited_tool")), ct);

        // 先查一次让它进缓存
        Assert.Equal(2, (await scope.Registry.GetEnabledForAsync(new ToolCaller(p.B, false), ct)).Count);

        await scope.Sender.SendAsync(new SetAgentToolGrantsCommand(limited.Id, new SetToolGrantsDto([p.A], [])), ct);
        Assert.Single(await scope.Registry.GetEnabledForAsync(new ToolCaller(p.B, false), ct));
    }

    [Fact]
    public async Task 授权管理闭环_覆盖_恢复公开_受限标记()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var p = SeedPrincipals(scope.Db);
        var tool = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("open_tool")), ct);

        var initial = await scope.Sender.SendAsync(new GetAgentToolGrantsQuery(tool.Id), ct);
        Assert.Empty(initial.UserIds);
        Assert.Empty(initial.RoleIds);
        Assert.NotEmpty(initial.AvailableUsers);
        Assert.NotEmpty(initial.AvailableRoles);

        var saved = await scope.Sender.SendAsync(new SetAgentToolGrantsCommand(tool.Id, new SetToolGrantsDto([p.A], [p.RoleId])), ct);
        Assert.Contains(p.A, saved.UserIds);
        Assert.Contains(p.RoleId, saved.RoleIds);

        var list = await scope.Sender.SendAsync(new ListAgentToolsQuery(), ct);
        Assert.True(list.Single(x => x.Id == tool.Id).Restricted);

        var cleared = await scope.Sender.SendAsync(new SetAgentToolGrantsCommand(tool.Id, new SetToolGrantsDto([], [])), ct);
        Assert.Empty(cleared.UserIds);
        Assert.Empty(cleared.RoleIds);
        Assert.False((await scope.Sender.SendAsync(new ListAgentToolsQuery(), ct)).Single(x => x.Id == tool.Id).Restricted);
    }

    [Fact]
    public async Task 授权到不存在的用户或角色直接拒绝()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var tool = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto("open_tool")), ct);

        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new SetAgentToolGrantsCommand(tool.Id, new SetToolGrantsDto([987654], [])), ct));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new SetAgentToolGrantsCommand(tool.Id, new SetToolGrantsDto([], [987654])), ct));
        Assert.Empty((await scope.Sender.SendAsync(new GetAgentToolGrantsQuery(tool.Id), ct)).UserIds);
    }
}
