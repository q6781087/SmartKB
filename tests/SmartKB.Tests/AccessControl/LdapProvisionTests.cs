using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using SmartKB.Api.Ldap;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Ldap;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.AccessControl;

/// <summary>
/// LDAP 可选登录（v1.6）：本地优先；LDAP 验证通过自动开通账号并挂默认角色；
/// 禁用账号即使 LDAP 通过也拒绝；LDAP 未命中按普通登录失败处理。
/// </summary>
public class LdapProvisionTests
{
    private sealed class FakeLdap(LdapUserInfo? result) : ILdapDirectory
    {
        public int Calls { get; private set; }

        public Task<LdapUserInfo?> AuthenticateAsync(string username, string password, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private static async Task<(SmartKbDbContext Db, AuthService Svc, FakeLdap Ldap)> SetupAsync(
        LdapUserInfo? ldapResult, string? defaultRole = "售后")
    {
        var db = TestDb.Create();
        db.Users.Add(new User
        {
            Id = 1, Username = "local", DisplayName = "本地用户",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("good-pw")
        });
        db.Roles.Add(new Role { Id = 5, Name = "售后" });
        await db.SaveChangesAsync();

        var ldap = new FakeLdap(ldapResult);
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "SmartKB",
                ["Jwt:Audience"] = "SmartKB",
                ["Jwt:SecretKey"] = new string('k', 48),
                ["Jwt:ExpireMinutes"] = "720"
            }).Build();
        var svc = new AuthService(new UserStore(db), new RoleStore(db),
            new TokenService(config), ldap, Options.Create(new LdapOptions
            {
                Enabled = true, Server = "ad.corp.local", BaseDn = "DC=corp,DC=local",
                DefaultRole = defaultRole
            }));
        return (db, svc, ldap);
    }

    // 本地密码正确，不触发 LDAP。
    [Fact]
    public async Task ValidLocalPassword_SkipsLdap()
    {
        var (db, svc, ldap) = await SetupAsync(new LdapUserInfo("local", "x"));
        var resp = await svc.LoginAsync(new LoginRequest("local", "good-pw"));
        Assert.Equal("本地用户", resp.User.DisplayName);
        Assert.Equal(0, ldap.Calls);
    }

    // 本地密码错误，LDAP 通过，用既有账号登录。
    [Fact]
    public async Task LdapLogin_ReusesAccountAfterLocalPasswordFailure()
    {
        var (db, svc, _) = await SetupAsync(new LdapUserInfo("local", "本地用户"));
        var resp = await svc.LoginAsync(new LoginRequest("local", "ldap-pw"));
        Assert.Equal(1, resp.User.Id);
        Assert.Equal(1, await db.Users.CountAsync(cancellationToken: TestContext.Current.CancellationToken)); // 不重复建档
    }

    // 新用户通过 LDAP 验证后自动开通账号并分配默认角色，不能使用本地密码登录。
    [Fact]
    public async Task LdapLogin_ProvisionsNewUserWithDefaultRoleAndNoLocalLogin()
    {
        var (db, svc, _) = await SetupAsync(new LdapUserInfo("zhang.san", "张三"));
        var resp = await svc.LoginAsync(new LoginRequest("zhang.san", "ad-pw"));

        Assert.Equal("张三", resp.User.DisplayName);
        var user = await db.Users.Include(u => u.Roles).SingleAsync(u => u.Username == "zhang.san", cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(user.IsAdmin);
        Assert.Equal("售后", user.Roles.Single().Name);
        // 随机密码哈希：本地密码路径不可登录
        Assert.False(BCrypt.Net.BCrypt.Verify("ad-pw", user.PasswordHash));
    }

    // 陌生用户，LDAP 未命中，按登录失败处理。
    [Fact]
    public async Task UnknownUser_FailsLoginWhenLdapHasNoMatch()
    {
        var (db, svc, ldap) = await SetupAsync(null);
        await Assert.ThrowsAsync<BusinessRuleException>(() =>
            svc.LoginAsync(new LoginRequest("ghost", "pw")));
        Assert.Equal(0, await db.Users.CountAsync(u => u.Username == "ghost", cancellationToken: TestContext.Current.CancellationToken));
    }

    // 已禁用账号，LDAP 通过也拒绝。
    [Fact]
    public async Task DisabledAccount_RejectsSuccessfulLdapLogin()
    {
        var (db, svc, _) = await SetupAsync(new LdapUserInfo("local", "本地用户"));
        var user = await db.Users.SingleAsync(u => u.Id == 1, cancellationToken: TestContext.Current.CancellationToken);
        user.IsActive = false;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<BusinessRuleException>(() =>
            svc.LoginAsync(new LoginRequest("local", "ldap-pw")));
    }

    // 过滤器值，转义 RFC4515 特殊字符，防 LDAP 注入。
    [Fact]
    public void FilterValue_EscapesRfc4515SpecialCharacters()
    {
        Assert.Equal(@"a\5cb\28c\29d\2ae", LdapDirectoryService.EscapeFilterValue(@"a\b(c)d*e"));
        Assert.Equal(@"x\00y", LdapDirectoryService.EscapeFilterValue("x\0y"));
    }
}
