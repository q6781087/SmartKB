using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Application.Common;
using SmartKB.Application.Features.KnowledgeBases;
using SmartKB.Application.Features.Permissions;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.Documents;

public class CreateKnowledgeBaseTests
{
    // 建库为创建者写入直接管理权，降级后仍可见并管理。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatorGrant_PreservesManagementAfterRoleDowngrade(bool admin)
    {
        var ct = TestContext.Current.CancellationToken;
        using var creator = new CqrsTestScope(userId: 3, isAdmin: admin);
        creator.Db.Users.Add(new User { Id = 3, Username = "builder", DisplayName = "建库者" });
        await creator.Db.SaveChangesAsync(ct);
        var created = await creator.Sender.SendAsync(new CreateKnowledgeBaseCommand(new("新库", null, "[]", false)), ct);
        Assert.True(created.Id > 0);
        var grant = Assert.Single(creator.Db.Permissions);
        Assert.Equal(created.Id, grant.KbId);
        Assert.Equal(3, grant.UserId);
        Assert.Equal(PermissionLevel.Manage, grant.Level);

        using var user = new CqrsTestScope(db: creator.Db, userId: 3);
        Assert.Equal(created.Id, Assert.Single(await user.Sender.SendAsync(new ListKnowledgeBasesQuery(), ct)).Id);
        Assert.Single(await user.Sender.SendAsync(new ListKbPermissionsQuery(created.Id), ct));
        var updated = await user.Sender.SendAsync(
            new UpdateKnowledgeBaseCommand(created.Id, new("改名", null, "[]", true)), ct);
        Assert.Equal("改名", updated.Name);
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await user.Sender.SendAsync(new DeleteKnowledgeBaseCommand(created.Id), ct));
    }

    // 知识库名称按数据库字符数校验，补充平面汉字只计一次。
    [Fact]
    public async Task NameValidation_CountsSupplementaryCharactersOnce()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var name = new string('库', 127) + "𠮷";
        var created = await scope.Sender.SendAsync(new CreateKnowledgeBaseCommand(new(name, null, "[]", false)), ct);
        Assert.Equal(name, created.Name);
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateKnowledgeBaseCommand(created.Id, new(name + "库", null, "[]", false)), ct));
        Assert.Equal(name, Assert.Single(scope.Db.KnowledgeBases).Name);
    }

    // 重名建库，不产生库与授权。
    [Fact]
    public async Task DuplicateName_CreatesNeitherKnowledgeBaseNorGrant()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var command = new CreateKnowledgeBaseCommand(new("同名库", null, "[]", false));
        await scope.Sender.SendAsync(command, ct);
        await Assert.ThrowsAsync<BusinessRuleException>(async () => await scope.Sender.SendAsync(command, ct));
        Assert.Single(scope.Db.KnowledgeBases);
        Assert.Single(scope.Db.Permissions);
    }

    // 字段定义不合法时拒绝建库且不产生授权。
    [Theory]
    [InlineData("null")]
    [InlineData("[1]")]
    [InlineData("[{\"name\":1,\"label\":\"标题\"}]")]
    [InlineData("[{\"name\":\"n\",\"label\":\"标题\",\"type\":false}]")]
    [InlineData("[{\"name\":\"n\",\"label\":\"标题\"},{\"name\":\"n\",\"label\":\"重复\"}]")]
    public async Task InvalidFields_PreventKnowledgeBaseAndGrantCreation(string schema)
    {
        using var scope = new CqrsTestScope();
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new CreateKnowledgeBaseCommand(new("新库", null, schema, false)),
                TestContext.Current.CancellationToken));
        Assert.Empty(scope.Db.KnowledgeBases);
        Assert.Empty(scope.Db.Permissions);
    }
}
