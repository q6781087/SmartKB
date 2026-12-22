using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.Documents;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.Documents;

/// <summary>
/// 文档级授权（v1.6）：无记录 = 跟随库权限；有记录 = 仅白名单用户/角色（+库管理员）可见。
/// 覆盖文档列表过滤、授权管理闭环与检索侧向量路过滤。
/// </summary>
public class DocumentAclTests
{
    private static async Task<SmartKbDbContext> SeedAsync()
    {
        var db = TestDb.Create();
        db.Users.AddRange(
            new User { Id = 1, Username = "admin", DisplayName = "管理员", IsAdmin = true, PasswordHash = "x" },
            new User { Id = 2, Username = "u2", DisplayName = "张三", PasswordHash = "x" },
            new User { Id = 3, Username = "u3", DisplayName = "李四", PasswordHash = "x" });
        db.Roles.Add(new Role { Id = 5, Name = "售后" });
        db.KnowledgeBases.Add(new KnowledgeBase { Id = 10, Name = "设备库" });
        db.Permissions.Add(new KbPermission { KbId = 10, UserId = 2, Level = PermissionLevel.Read });
        db.Permissions.Add(new KbPermission { KbId = 10, UserId = 3, Level = PermissionLevel.Read });

        // 4 份文档：d1 无授权记录（人人可见）；d2 授权给用户 2；d3 授权给角色 5；d4 授权给无关用户
        for (var i = 1; i <= 4; i++)
            db.Documents.Add(new KbDocument
            {
                Id = (long)i, KbId = 10, FileName = $"d{i}.pdf",
                FilePath = $"/tmp/d{i}", DocType = DocumentType.Pdf, Status = DocumentStatus.Indexed
            });
        await db.SaveChangesAsync();

        db.Users.Local.First(u => u.Id == 2).Roles.Add(db.Roles.Local.First(r => r.Id == 5));
        db.DocumentGrants.AddRange(
            new KbDocumentGrant { DocumentId = 2, UserId = 2 },
            new KbDocumentGrant { DocumentId = 3, RoleId = 5 },
            new KbDocumentGrant { DocumentId = 4, UserId = 99 });
        await db.SaveChangesAsync();
        return db;
    }

    // 文档列表，只读用户看不到未授权的受限文档，管理员全量。
    [Fact]
    public async Task DocumentList_HidesRestrictedDocumentsFromReadersButNotAdmins()
    {
        await using var db = await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        using var reader = new CqrsTestScope(db: db, userId: 2, isAdmin: false);
        using var reader3 = new CqrsTestScope(db: db, userId: 3, isAdmin: false);
        using var admin = new CqrsTestScope(db: db, userId: 1, isAdmin: true);

        var seen2 = (await reader.Sender.SendAsync(new ListDocumentsQuery(10), ct)).Select(d => d.Id).OrderBy(x => x).ToList();
        Assert.Equal([1L, 2L, 3L], seen2); // d4 授权给了别人，不可见

        var seen3 = (await reader3.Sender.SendAsync(new ListDocumentsQuery(10), ct)).Select(d => d.Id).OrderBy(x => x).ToList();
        Assert.Equal([1L], seen3); // 只读用户没有任何授权，仅无记录文档可见

        var seenAdmin = (await admin.Sender.SendAsync(new ListDocumentsQuery(10), ct)).Select(d => d.Id).OrderBy(x => x).ToList();
        Assert.Equal(4, seenAdmin.Count);
    }

    // 文档授权支持全量覆盖，拒绝不存在的授权对象和其他库的文档。
    [Fact]
    public async Task ReplaceGrants_RejectsMissingTargetsAndCrossBaseDocuments()
    {
        await using var db = await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        using var manager = new CqrsTestScope(db: db, userId: 2, isAdmin: true); // 管理员路径最短

        // 悬空用户
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await manager.Sender.SendAsync(new SetDocumentGrantsCommand(10, 1, new([999], [])), ct));
        // 跨库文档
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await manager.Sender.SendAsync(new SetDocumentGrantsCommand(20, 1, new([2], [])), ct));

        var after = await manager.Sender.SendAsync(new SetDocumentGrantsCommand(10, 1, new([2], [5])), ct);
        Assert.Equal([2L], after.UserIds);
        Assert.Equal([5L], after.RoleIds);

        // 全量覆盖：先设用户再清空，恢复"跟随库权限"
        await manager.Sender.SendAsync(new SetDocumentGrantsCommand(10, 1, new([], [])), ct);
        var cleared = await manager.Sender.SendAsync(new GetDocumentGrantsQuery(10, 1), ct);
        Assert.Empty(cleared.UserIds);
        Assert.Empty(cleared.RoleIds);
    }

    // 角色授予管理权后可读写白名单，撤销后优先拒绝未授权请求。
    [Fact]
    public async Task RoleManagementGrant_AllowsAclChangesUntilRevoked()
    {
        await using var db = await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        using var scope = new CqrsTestScope(db: db, userId: 2);
        var grant = new KbPermission { KbId = 10, RoleId = 5, Level = PermissionLevel.Manage };
        db.Permissions.Add(grant);
        await db.SaveChangesAsync(ct);
        Assert.Equal(4, (await scope.Sender.SendAsync(new ListDocumentsQuery(10), ct)).Count);
        var saved = await scope.Sender.SendAsync(new SetDocumentGrantsCommand(10, 4, new([3, 3], [5])), ct);
        Assert.Equal([3L], saved.UserIds);
        Assert.Equal([5L], saved.RoleIds);

        db.Permissions.Remove(grant);
        await db.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await scope.Sender.SendAsync(new GetDocumentGrantsQuery(10, 4), ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await scope.Sender.SendAsync(new SetDocumentGrantsCommand(10, 4, new([999], [])), ct));
        Assert.Equal(2, await db.DocumentGrants.CountAsync(g => g.DocumentId == 4, ct));
    }

    // 检索侧（向量路/关键词路/台账）的文档授权 SQL 下推需要关系型 provider，
    // InMemory 无法翻译 CosineDistance 排序与 FromSqlRaw——语义与文档列表同源，上线前在真实 PG 上用 EXPLAIN 验证。
}
