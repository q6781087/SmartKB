using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Auth;
using SmartKB.Api.Controllers;
using SmartKB.Api.Gateway;
using SmartKB.Application.Services;
using SmartKB.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Tests;

/// <summary>OpenAI 请求体解析与知识库路由（纯函数，不需要起服务）</summary>
public class GatewayProtocolTests
{
    private static GatewayChatRequest Parse(string json, int maxMessages = 32, int maxQuestion = 8000)
    {
        using var doc = JsonDocument.Parse(json);
        return GatewayRequestParser.Parse(doc.RootElement, maxMessages, maxQuestion);
    }

    [Fact]
    public void 解析标准请求_model路由与多轮历史()
    {
        const string json = """
        {
          "model": "smartkb:1,2",
          "messages": [
            {"role": "system", "content": "你是助手"},
            {"role": "user", "content": "上一轮问题"},
            {"role": "assistant", "content": "上一轮回答"},
            {"role": "user", "content": "本轮问题"}
          ],
          "stream": true,
          "stream_options": {"include_usage": true},
          "temperature": 0.5,
          "max_tokens": 1024,
          "session_id": 7
        }
        """;
        var req = Parse(json);

        Assert.Equal("本轮问题", req.Question);
        Assert.Equal("你是助手", req.SystemPrompt);
        Assert.True(req.Stream);
        Assert.True(req.IncludeUsage);
        Assert.Equal(new long[] { 1, 2 }, req.KbIds);
        Assert.Equal(7L, req.SessionId);
        Assert.Equal(0.5f, req.Temperature);
        Assert.Equal(1024, req.MaxTokens);

        var history = GatewayRequestParser.ToHistory(req);
        Assert.Equal(2, history.Count);
        Assert.Equal(SmartKB.Domain.Enums.ChatMessageRole.User, history[0].Role);
        Assert.Equal("上一轮问题", history[0].Content);
        Assert.Equal(SmartKB.Domain.Enums.ChatMessageRole.Assistant, history[1].Role);
    }

    [Fact]
    public void kb_ids优先于model_未知model不报错()
    {
        var a = Parse("""{"model":"smartkb:9","kb_ids":[3,4],"messages":[{"role":"user","content":"Q"}]}""");
        Assert.Equal(new long[] { 3, 4 }, a.KbIds);

        var b = Parse("""{"model":"gpt-4o","messages":[{"role":"user","content":"Q"}]}""");
        Assert.Empty(b.KbIds);
        Assert.False(b.Stream);
        Assert.Null(b.SessionId);

        var c = Parse("""{"model":"smartkb:all","messages":[{"role":"user","content":"Q"}]}""");
        Assert.Empty(c.KbIds);
    }

    [Fact]
    public void 多模态content只取文本片段()
    {
        var req = Parse("""
        {"messages":[{"role":"user","content":[
          {"type":"text","text":"第一段"},
          {"type":"image_url","image_url":{"url":"https://x/y.png"}},
          {"type":"text","text":"第二段"}
        ]}]}
        """);
        Assert.Equal("第一段\n第二段", req.Question);
    }

    [Fact]
    public void 非法请求一律返回可读错误()
    {
        Assert.Throws<GatewayRequestException>(() => Parse("""{"messages":[]}"""));
        Assert.Throws<GatewayRequestException>(() =>
            Parse("""{"messages":[{"role":"assistant","content":"A"}]}"""));
        Assert.Throws<GatewayRequestException>(() =>
            Parse("""{"model":"smartkb:a","messages":[{"role":"user","content":"Q"}]}"""));
        Assert.Throws<GatewayRequestException>(() =>
            Parse("""{"kb_ids":["x"],"messages":[{"role":"user","content":"Q"}]}"""));
        Assert.Throws<GatewayRequestException>(() =>
            Parse("""{"temperature":9,"messages":[{"role":"user","content":"Q"}]}"""));
        Assert.Throws<GatewayRequestException>(() =>
            Parse("""{"max_tokens":1,"messages":[{"role":"user","content":"Q"}]}"""));
        Assert.Throws<GatewayRequestException>(() =>
            Parse("""{"messages":[{"role":"user","content":"一二三四五六七八九十"}]}""",
                maxQuestion: 5));
        Assert.Throws<GatewayRequestException>(() => Parse("""
        {"messages":[{"role":"user","content":"1"},{"role":"user","content":"2"},
                     {"role":"user","content":"3"},{"role":"user","content":"4"}]}
        """, maxMessages: 3));
    }

    [Fact]
    public void 鉴权配置项必须三者齐备才算启用()
    {
        Assert.False(new GatewayAuthOptions { Enabled = true, ApiKey = "k" }.Configured);
        Assert.False(new GatewayAuthOptions { Enabled = true, ServiceUsername = "svc" }.Configured);
        Assert.False(new GatewayAuthOptions { ApiKey = "k", ServiceUsername = "svc" }.Configured);
        Assert.True(new GatewayAuthOptions
        {
            Enabled = true, ApiKey = "k", ServiceUsername = "svc"
        }.Configured);
    }
}

/// <summary>密钥比对：定长哈希比较，不因长度或前缀误判（纯函数）</summary>
public class GatewaySecretComparerTests
{
    [Fact]
    public void 定长比较_不因长度或前缀误判()
    {
        Assert.True(GatewaySecretComparer.Matches("token-123", "token-123"));
        Assert.False(GatewaySecretComparer.Matches("token-123", "token-124"));
        Assert.False(GatewaySecretComparer.Matches("token", "token-123"));
        Assert.False(GatewaySecretComparer.Matches("", "token-123"));
        Assert.False(GatewaySecretComparer.Matches(null, "token-123"));
        Assert.False(GatewaySecretComparer.Matches("token-123", null));
    }
}

/// <summary>凭据 → 身份：静态 Key 绑定服务账号、账号缺失属配置错误（不再需要 HttpContext）</summary>
public class GatewayAuthServiceTests
{
    private static (SmartKbDbContext Db, GatewayAuthService Auth) NewService(
        GatewayAuthOptions options, bool createUser = true)
    {
        var db = TestDb.Create();
        if (createUser)
        {
            db.Users.Add(new User
            {
                Username = "svc", DisplayName = "接口服务账号",
                PasswordHash = "x", IsActive = true, IsAdmin = false
            });
            db.SaveChanges();
        }
        var auth = new GatewayAuthService(Options.Create(options), new UserStore(db));
        return (db, auth);
    }

    private static GatewayAuthOptions Ready() => new()
    {
        Enabled = true, ApiKey = "s3cr3t", ServiceUsername = "svc"
    };

    [Fact]
    public async Task 静态Key命中后绑定服务账号且身份不含密钥()
    {
        var (db, auth) = NewService(Ready());
        using (db)
        {
            Assert.True(auth.IsConfigured);
            Assert.True(auth.MatchesServiceKey("s3cr3t"));
            Assert.False(auth.MatchesServiceKey("wrong"));

            var identity = await auth.ResolveServiceAccountAsync(TestContext.Current.CancellationToken);
            Assert.Equal("svc", identity.Username);
            Assert.False(identity.IsAdmin);
            Assert.DoesNotContain("s3cr3t", identity.ToString());
        }
    }

    [Fact]
    public async Task 服务账号缺失视为配置错误而非认证失败()
    {
        var (db, auth) = NewService(Ready(), createUser: false);
        using (db)
        {
            await Assert.ThrowsAsync<GatewayAuthException>(() =>
                auth.ResolveServiceAccountAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public void 配置不完整时静态Key一律不匹配()
    {
        var (db, auth) = NewService(new GatewayAuthOptions { Enabled = true, ApiKey = "s3cr3t" });
        using (db)
        {
            Assert.False(auth.IsConfigured);
            Assert.False(auth.MatchesServiceKey("s3cr3t"));
        }
    }

    [Fact]
    public void claims映射为身份_用户名缺失时兜底为通用名()
    {
        var (db, auth) = NewService(Ready());
        using (db)
        {
            Assert.Equal(new GatewayIdentity(7, "张三", true),
                auth.FromVerifiedClaims(new GatewayClaims(7, "张三", true)));
            Assert.Equal("jwt-user", auth.FromVerifiedClaims(new GatewayClaims(8, null, false)).Username);
        }
    }
}

/// <summary>Bearer 头解析：入参是裸字符串，可脱离 HttpContext 验证</summary>
public class BearerTokenReaderTests
{
    private static readonly AuthorizationHeaderBearerReader Reader = new();

    [Fact]
    public void 标准Bearer头_取出原文() =>
        Assert.Equal("token-123", Reader.Read("Bearer token-123"));

    [Fact]
    public void 方案大小写不敏感且去除尾随空格() =>
        Assert.Equal("token-123", Reader.Read("bearer token-123   "));

    [Fact]
    public void 非Bearer方案与空头_返回null()
    {
        Assert.Null(Reader.Read("Basic dXNlcjpwYXNz"));
        Assert.Null(Reader.Read(""));
        Assert.Null(Reader.Read(null));
    }

    [Fact]
    public void 只有方案没有凭据时_返回空串由编排层判为无效() =>
        Assert.Equal(string.Empty, Reader.Read("Bearer "));
}

/// <summary>claims 口径：用户标识优先 NameIdentifier 兼容 sub，管理员判定与控制器同源</summary>
public class JwtClaimMapperTests
{
    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, authenticationType: "test"));

    [Fact]
    public void 优先取NameIdentifier_缺失时兼容sub()
    {
        var both = JwtClaimMapper.Map(Principal(
            new Claim(ClaimTypes.NameIdentifier, "11"), new Claim("sub", "22")));
        Assert.Equal(11, both!.UserId);

        var onlySub = JwtClaimMapper.Map(Principal(new Claim("sub", "33")));
        Assert.Equal(33, onlySub!.UserId);
    }

    [Fact]
    public void 无用户标识或标识非法_返回null()
    {
        Assert.Null(JwtClaimMapper.Map(Principal(new Claim(ClaimTypes.Name, "张三"))));
        Assert.Null(JwtClaimMapper.Map(Principal(new Claim("sub", "abc"))));
        Assert.Null(JwtClaimMapper.Map(null));
    }

    [Fact]
    public void 管理员判定以admin角色为真相源_并兼容旧isadmin声明()
    {
        var byRole = JwtClaimMapper.Map(Principal(
            new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Role, SystemRoles.Admin)));
        Assert.True(byRole!.IsAdmin);

        var byClaim = JwtClaimMapper.Map(Principal(
            new Claim(ClaimTypes.NameIdentifier, "2"), new Claim("isadmin", "true")));
        Assert.True(byClaim!.IsAdmin);

        var plain = JwtClaimMapper.Map(Principal(new Claim(ClaimTypes.NameIdentifier, "3")));
        Assert.False(plain!.IsAdmin);
    }
}

/// <summary>编排：静态 Key 优先且命中即短路；不命中才回落到 JWT；无凭据直接拒绝</summary>
public class GatewayAuthenticatorTests
{
    private sealed class StubAuthService : IGatewayAuthService
    {
        public bool ServiceAccountResolved { get; private set; }
        public bool IsConfigured => true;

        public bool MatchesServiceKey(string? suppliedKey) => suppliedKey == "svc-key";

        public Task<GatewayIdentity> ResolveServiceAccountAsync(CancellationToken ct = default)
        {
            ServiceAccountResolved = true;
            return Task.FromResult(new GatewayIdentity(42, "svc", false));
        }

        public GatewayIdentity FromVerifiedClaims(GatewayClaims claims) =>
            new(claims.UserId, claims.Username ?? "jwt-user", claims.IsAdmin);
    }

    /// <summary>用桩替换认证管道；被调用即抛出，用来断言"没有走 JWT 分支"</summary>
    private sealed class StubAuthenticationService(AuthenticateResult? result) : IAuthenticationService
    {
        public int Calls { get; private set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            Calls++;
            if (result is null) throw new InvalidOperationException("不应调用 JWT 认证");
            return Task.FromResult(result);
        }

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal,
            AuthenticationProperties? properties) => Task.CompletedTask;

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;
    }

    private static DefaultHttpContext ContextOf(string? header, AuthenticateResult? jwt)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IAuthenticationService>(new StubAuthenticationService(jwt))
                .BuildServiceProvider()
        };
        if (header is not null) http.Request.Headers.Authorization = header;
        return http;
    }

    [Fact]
    public async Task 静态Key命中_直接返回绑定账号且不触发JWT验签()
    {
        var service = new StubAuthService();
        var auth = new GatewayAuthenticator(
            service, new AuthorizationHeaderBearerReader(),
            NullLogger<GatewayAuthenticator>.Instance);
        var http = ContextOf("Bearer svc-key", jwt: null); // 若走 JWT 会抛

        var identity = await auth.AuthenticateAsync(http, TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        Assert.Equal(42, identity.UserId);
        Assert.True(service.ServiceAccountResolved);
    }

    [Fact]
    public async Task 静态Key不命中_回落到JWT身份()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "9"), new Claim("isadmin", "true")], "test"));
        var auth = new GatewayAuthenticator(
            new StubAuthService(), new AuthorizationHeaderBearerReader(),
            NullLogger<GatewayAuthenticator>.Instance);
        var http = ContextOf("Bearer other", AuthenticateResult.Success(
            new AuthenticationTicket(principal, "Bearer")));

        var identity = await auth.AuthenticateAsync(http, TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        Assert.Equal(9, identity.UserId);
        Assert.True(identity.IsAdmin);
        Assert.Equal("jwt-user", identity.Username);
    }

    [Fact]
    public async Task 无凭据头_直接拒绝且不触发任何校验()
    {
        var auth = new GatewayAuthenticator(
            new StubAuthService(), new AuthorizationHeaderBearerReader(),
            NullLogger<GatewayAuthenticator>.Instance);
        var http = ContextOf(null, jwt: null); // 若走 JWT 会抛

        Assert.Null(await auth.AuthenticateAsync(http, TestContext.Current.CancellationToken));
    }
}

public class GatewayControllerTests
{
    private sealed class FakeAuth(bool ready) : IGatewayAuthenticator
    {
        public bool IsReady => ready;

        public Task<GatewayIdentity?> AuthenticateAsync(HttpContext http, CancellationToken ct) =>
            Task.FromResult<GatewayIdentity?>(new GatewayIdentity(1, "x", false));
    }

    [Fact]
    public async Task 网关默认关闭时返回OpenAI格式错误()
    {
        var controller = new GatewayController(
            Options.Create(new GatewayProtocolOptions()), new FakeAuth(false),
            null!, null!, null!, null!, null!, NullLogger<GatewayController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.Models(TestContext.Current.CancellationToken);
        var content = Assert.IsType<ContentResult>(result);
        Assert.Equal(503, content.StatusCode);
        Assert.Contains("\"error\"", content.Content!);
        Assert.Contains("server_error", content.Content!);
    }
}
