using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Api;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.Permissions;
using SmartKB.Application.Ldap;
using SmartKB.Application.Services;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.AccessControl;

/// <summary>
/// admin 角色与 IsAdmin 统一（单一真相源）：写入由角色派生、读取兼容旧列/旧 token，
/// 以及 KbPermission 用 KbId 做外键、不再生成 KnowledgeBaseId 影子列。
/// </summary>
public class AdminRoleUnificationTests
{
    private static IConfiguration JwtConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "SmartKB",
            ["Jwt:Audience"] = "SmartKB",
            ["Jwt:SecretKey"] = new string('k', 48),
            ["Jwt:ExpireMinutes"] = "720"
        }).Build();

    private static Role AdminRole() => new() { Id = 1, Name = SystemRoles.Admin, IsSystem = true };

    private sealed class NoLdap : ILdapDirectory
    {
        public Task<LdapUserInfo?> AuthenticateAsync(string username, string password, CancellationToken ct = default)
            => Task.FromResult<LdapUserInfo?>(null);
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "test"));

    // ---------- 判定助手 ----------

    // 判断 admin 角色时忽略大小写，普通角色不具备管理员权限。
    [Fact]
    public void RoleName_MatchesOnlyAdminIgnoringCase()
    {
        Assert.True(SystemRoles.IsAdmin(["admin"]));
        Assert.True(SystemRoles.IsAdmin(["Admin"]));
        Assert.False(SystemRoles.IsAdmin(["kb_manager", "user"]));
        Assert.False(SystemRoles.IsAdmin([]));
    }

    // 只要用户具有 admin 角色，即使管理员标志为 false 也按管理员处理。
    [Fact]
    public void AdminRole_OverridesFalseAdminFlag()
    {
        var user = new User { Id = 1, IsAdmin = false };
        user.Roles.Add(AdminRole());

        Assert.True(user.IsSystemAdmin());
        Assert.True(user.Roles.HasAdminRole());
    }

    // ---------- ClaimsPrincipal / JWT ----------

    // 仅凭 admin 角色声明即可识别系统管理员。
    [Fact]
    public void Claims_RecognizeAdminRoleAlone()
    {
        var p = Principal(new Claim(ClaimTypes.Role, SystemRoles.Admin));
        Assert.True(p.IsAdmin());
    }

    // 兼容旧令牌中的 isadmin 声明。
    [Fact]
    public void Claims_AcceptLegacyAdminFlag()
    {
        var p = Principal(new Claim("isadmin", "true"));
        Assert.True(p.IsAdmin());
    }

    // 普通用户的声明不授予系统管理员权限。
    [Fact]
    public void Claims_RejectRegularUsersAsAdmins()
    {
        var p = Principal(new Claim(ClaimTypes.Role, "kb_manager"), new Claim("isadmin", "false"));
        Assert.False(p.IsAdmin());
    }

    // 签发 JWT 时按 admin 角色设置 isadmin 声明，不依赖数据库标志。
    [Fact]
    public void Jwt_DerivesAdminClaimFromRoles()
    {
        var user = new User
        {
            Id = 7, Username = "lee", DisplayName = "Lee",
            PasswordHash = "x", IsAdmin = false
        };
        user.Roles.Add(AdminRole());

        var token = new TokenService(JwtConfig()).GenerateToken(user);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);

        Assert.Equal("true", jwt.Claims.Single(c => c.Type == "isadmin").Value);
        // TokenService 直接写 ClaimTypes.Role，payload 里保留该 URI（与 RoleClaimType 默认值一致）
        Assert.Contains(jwt.Claims, c => c.Type == ClaimTypes.Role && c.Value == SystemRoles.Admin);
    }

    // ---------- 用户管理：请求里的 IsAdmin 一律忽略 ----------

    // 创建用户时若指定 admin 角色，即使请求标志为 false 仍保存为管理员。
    [Fact]
    public async Task CreateUser_AdminRoleOverridesFalseFlag()
    {
        await using var db = TestDb.Create();
        db.Roles.Add(AdminRole());
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var svc = new UserService(new UserStore(db), new RoleStore(db));

        var dto = await svc.CreateAsync(new CreateUserRequest(
            "lee", "password123", "Lee", null, IsAdmin: false, [1]));

        Assert.True(dto.IsAdmin);
        var entity = await db.Users.Include(u => u.Roles).SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(entity.IsAdmin);
        Assert.True(entity.IsSystemAdmin());
    }

    // 创建用户时未指定 admin 角色，即使 IsAdmin 为 true 也保存为普通用户。
    [Fact]
    public async Task CreateUser_IgnoresTrueFlagWithoutAdminRole()
    {
        await using var db = TestDb.Create();
        var svc = new UserService(new UserStore(db), new RoleStore(db));

        var dto = await svc.CreateAsync(new CreateUserRequest(
            "lee", "password123", "Lee", null, IsAdmin: true, []));

        Assert.False(dto.IsAdmin);
        Assert.False((await db.Users.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).IsAdmin);
    }

    // 移除 admin 角色时同步清除管理员标志。
    [Fact]
    public async Task UpdateUser_ClearsAdminFlagWhenRoleIsRemoved()
    {
        await using var db = TestDb.Create();
        db.Roles.Add(AdminRole());
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var svc = new UserService(new UserStore(db), new RoleStore(db));
        var created = await svc.CreateAsync(new CreateUserRequest(
            "lee", "password123", "Lee", null, false, [1]));
        Assert.True(created.IsAdmin);

        var updated = await svc.UpdateAsync(created.Id,
            new UpdateUserRequest("Lee2", null, true, IsAdmin: true, []));

        Assert.False(updated.IsAdmin);
        Assert.False((await db.Users.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).IsAdmin);
    }

    // ---------- 下游消费方 ----------

    // 登录响应和 JWT 均按 admin 角色判定管理员身份。
    [Fact]
    public async Task Login_ReportsRoleBasedAdminStatusConsistentWithJwt()
    {
        await using var db = TestDb.Create();
        var role = AdminRole();
        db.Roles.Add(role);
        db.Users.Add(new User
        {
            Id = 1, Username = "lee", DisplayName = "Lee",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("password123"),
            IsAdmin = false, Roles = [role]
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var svc = new AuthService(new UserStore(db), new RoleStore(db),
            new TokenService(JwtConfig()), new NoLdap(),
            Options.Create(new LdapOptions()));
        var response = await svc.LoginAsync(new LoginRequest("lee", "password123"));

        Assert.True(response.User.IsAdmin);
        Assert.Contains(SystemRoles.Admin, response.User.Roles);
    }

    // 管理员的可访问库列表返回 null，检索时不限制知识库。
    [Fact]
    public async Task AccessibleKnowledgeBases_ReturnNullForAdmin()
    {
        await using var db = TestDb.Create();
        var role = AdminRole();
        db.Roles.Add(role);
        db.Users.Add(new User
        {
            Id = 1, Username = "lee", DisplayName = "Lee", PasswordHash = "x",
            IsAdmin = false, Roles = [role]
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        using var scope = new CqrsTestScope(db: db);
        Assert.Null(await scope.Sender.SendAsync(new GetAccessibleKbIdsQuery(1), TestContext.Current.CancellationToken));
    }

    // ---------- EF 模型：外键配置 ----------

    // KbPermission 使用 KbId 外键，不生成 KnowledgeBaseId 影子列，删库时级联删除授权。
    [Fact]
    public void PermissionMapping_UsesKbIdWithCascadeAndNoShadowKey()
    {
        using var db = TestDb.Create();
        var entityType = db.Model.FindEntityType(typeof(KbPermission))!;

        Assert.Null(entityType.FindProperty("KnowledgeBaseId"));

        var fk = entityType.GetForeignKeys()
            .Single(f => f.PrincipalEntityType.ClrType == typeof(KnowledgeBase));
        Assert.Equal("KbId", Assert.Single(fk.Properties).Name);
        Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior);
    }
}
