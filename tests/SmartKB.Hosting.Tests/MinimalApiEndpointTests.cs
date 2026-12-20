using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.Api.Audit;
using SmartKB.Api.Endpoints;
using SmartKB.Api.Gateway;
using SmartKB.Api.Health;
using SmartKB.Api.Problems;
using SmartKB.Application;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.Domain.Entities;

namespace SmartKB.Hosting.Tests;

/// <summary>
/// 控制器 → Minimal API 渐进迁移的回归护栏。
///
/// 只钉住迁移中真正会丢语义的三件事（其余行为由 <c>SmartKB.Tests</c> 的单元测试覆盖）：
/// 1. <c>MapGroup + MapGet("")</c> 的路由是否真的等于原 <c>[Route] + [HttpGet]</c>
///    （不带尾斜杠也能命中，历史上有过踩坑）；
/// 2. <c>RequireAuthorization</c> 与原 <c>[Authorize]</c> 的 401/403 语义是否一致；
/// 3. MVC 全局 <c>AuditLogFilter</c> 不覆盖 Minimal API 端点，
///    <c>AuditLogEndpointFilter</c> 必须把 /api 下的写操作照样落库；
/// 4. 网关的 <c>ContentResult</c> 换成 <see cref="GatewayJsonResult"/> 后，
///    错误体与状态码仍与 OpenAI 兼容格式逐字段一致。
///
/// 刻意自己搭一个最小 host 而不复用 AppHost：不依赖数据库与 Aspire，
/// 几秒内跑完，定位问题时不至于被环境干扰。
/// </summary>
public sealed class MinimalApiEndpointTests
{
    /// <summary>
    /// 路由完整性护栏：全部受保护端点在无令牌时必须 401。
    ///
    /// 断言 401 而不是 404/405，等于同时证明「路径 + HTTP 方法 + 授权要求」三件事都注册正确——
    /// 迁移中最常见的失误恰恰是漏挂端点、写错路径段或丢了 RequireAuthorization，
    /// 这三种错误都会让本 Theory 变成 404 / 405 / 200，一眼可见。
    /// </summary>
    [Theory]
    [InlineData("GET", "/api/audit-logs")]
    [InlineData("GET", "/api/audit-logs/approvals")]
    [InlineData("GET", "/api/auth/me")]
    [InlineData("POST", "/api/auth/change-password")]
    [InlineData("GET", "/api/chats")]
    [InlineData("POST", "/api/chats")]
    [InlineData("GET", "/api/chats/1/messages")]
    [InlineData("DELETE", "/api/chats/1")]
    [InlineData("GET", "/api/users")]
    [InlineData("POST", "/api/users")]
    [InlineData("PUT", "/api/users/1")]
    [InlineData("PUT", "/api/users/1/password")]
    [InlineData("GET", "/api/roles")]
    [InlineData("POST", "/api/roles")]
    [InlineData("DELETE", "/api/roles/1")]
    [InlineData("GET", "/api/ai-usage/summary")]
    [InlineData("GET", "/api/ai-usage/daily")]
    [InlineData("GET", "/api/ai-usage/recent")]
    [InlineData("GET", "/api/eval/cases")]
    [InlineData("POST", "/api/eval/cases")]
    [InlineData("DELETE", "/api/eval/cases/1")]
    [InlineData("POST", "/api/eval/runs")]
    [InlineData("GET", "/api/eval/runs")]
    [InlineData("GET", "/api/kbs")]
    [InlineData("POST", "/api/kbs")]
    [InlineData("PUT", "/api/kbs/1")]
    [InlineData("DELETE", "/api/kbs/1")]
    [InlineData("GET", "/api/kbs/1/permissions")]
    [InlineData("POST", "/api/kbs/permissions")]
    [InlineData("DELETE", "/api/kbs/permissions/1")]
    [InlineData("GET", "/api/kbs/1/documents")]
    [InlineData("POST", "/api/kbs/1/documents")]
    [InlineData("POST", "/api/kbs/1/documents/2/retry")]
    [InlineData("DELETE", "/api/kbs/1/documents/2")]
    [InlineData("GET", "/api/kbs/1/documents/2/grants")]
    [InlineData("PUT", "/api/kbs/1/documents/2/grants")]
    [InlineData("GET", "/api/agent-tools")]
    [InlineData("GET", "/api/agent-tools/1")]
    [InlineData("POST", "/api/agent-tools")]
    [InlineData("PUT", "/api/agent-tools/1")]
    [InlineData("DELETE", "/api/agent-tools/1")]
    [InlineData("PATCH", "/api/agent-tools/1/enabled")]
    [InlineData("POST", "/api/agent-tools/test")]
    [InlineData("GET", "/api/agent-tools/1/grants")]
    [InlineData("PUT", "/api/agent-tools/1/grants")]
    [InlineData("GET", "/api/settings")]
    [InlineData("PUT", "/api/settings")]
    [InlineData("POST", "/api/settings/reset")]
    [InlineData("POST", "/api/settings/models/rebuild")]
    [InlineData("POST", "/api/settings/models/cancel")]
    [InlineData("POST", "/api/settings/models/test")]
    public async Task 受保护端点未携带令牌时一律返回401(string method, string path)
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>
    /// 移除 <c>AddControllers</c> 后 OpenAPI 仍要能产出文档。
    ///
    /// <c>MapOpenApi()</c> 在 .NET 8 时代依赖 MVC 的 ApiExplorer；现在只剩端点路由，
    /// 这条用例防止"开发环境诊断能力"在重构中悄悄消失。
    /// </summary>
    [Fact]
    public async Task 移除MVC管道后OpenAPI仍能生成文档()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var json = await client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);

        var paths = doc.RootElement.GetProperty("paths");
        foreach (var expected in new[] { "/api/kbs", "/api/settings", "/api/agent-tools", "/v1/models" })
            Assert.True(paths.TryGetProperty(expected, out _), $"OpenAPI 缺少路径 {expected}");
    }

    [Fact]
    public async Task 审计端点不带尾斜杠即可命中且管理员返回分页内容()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/audit-logs?pageSize=5");
        request.Headers.Add(TestAuthHandler.UserHeader, "admin");
        request.Headers.Add(TestAuthHandler.AdminHeader, "true");
        using var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        // 响应体结构必须仍是 AuditLogPageDto：items/total/page/pageSize/todayCount/todayFailures
        Assert.True(doc.RootElement.TryGetProperty("items", out _));
        Assert.True(doc.RootElement.TryGetProperty("todayFailures", out _));
    }

    [Theory]
    [InlineData("GET", "/api/eval/cases")]
    [InlineData("POST", "/api/eval/cases")]
    [InlineData("DELETE", "/api/eval/cases/1")]
    [InlineData("POST", "/api/eval/runs")]
    [InlineData("GET", "/api/eval/runs")]
    public async Task 评测接口拒绝非管理员且写操作留审计(string method, string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateApp(out var writer);
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add(TestAuthHandler.UserHeader, "bob");
        if (method == "POST") request.Content = JsonContent.Create(new { question = "q", expectedDocIds = new[] { 1 } });
        using var response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        if (method == "GET") Assert.Empty(writer.Entries);
        else Assert.Equal("eval", Assert.Single(writer.Entries).Category);
    }

    [Fact]
    public async Task 审计端点非管理员返回403ProblemDetails且带前端message()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/audit-logs");
        request.Headers.Add(TestAuthHandler.UserHeader, "bob");
        using var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(403, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(ProblemResponse.ForbiddenMessage,
            doc.RootElement.GetProperty("message").GetString());
    }

    // ---------- 健康端点：匿名精简 / 授权完整，两种可见面 ----------

    [Fact]
    public async Task 匿名健康端点只回精简版_不带任何诊断细节()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/health", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        Assert.Equal("degraded", root.GetProperty("status").GetString());

        var checks = root.GetProperty("checks");
        Assert.Equal(4, checks.GetArrayLength());
        foreach (var check in checks.EnumerateArray())
        {
            Assert.True(check.TryGetProperty("name", out _));
            Assert.True(check.TryGetProperty("status", out _));
            // 匿名响应的每一条都不该有 detail——存储路径、LLM 端点、错误消息全在 Detail 里
            Assert.False(check.TryGetProperty("detail", out _), "匿名健康检查泄漏了诊断细节");
        }

        // 双保险：整个响应体都不含敏感片段
        var raw = root.GetRawText();
        Assert.DoesNotContain("/app/storage", raw);
        Assert.DoesNotContain("refused", raw);
    }

    [Fact]
    public async Task 完整健康报告管理员可见且含诊断细节()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health/report");
        request.Headers.Add(TestAuthHandler.UserHeader, "admin");
        request.Headers.Add(TestAuthHandler.AdminHeader, "true");
        using var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var llm = Assert.Single(
            doc.RootElement.GetProperty("checks").EnumerateArray(),
            c => c.GetProperty("name").GetString() == "llm");
        Assert.Contains("refused", llm.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task 完整健康报告拒绝非管理员()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health/report");
        request.Headers.Add(TestAuthHandler.UserHeader, "bob");
        using var response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        using var anonymous = await client.GetAsync("/api/health/report", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    // ---------- 错误信封：四类来源都必须收敛到同一个 ProblemDetails ----------

    [Fact]
    public async Task 参数绑定失败返回400ProblemDetails()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/test/bind?page=abc", ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        Assert.Equal(400, root.GetProperty("status").GetInt32());
        Assert.Equal("请求参数格式不正确", root.GetProperty("message").GetString());
        // 技术描述留在 detail，前端只显示 message
        Assert.Contains("Failed to bind", root.GetProperty("detail").GetString());
        Assert.True(root.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task 业务规则异常返回400ProblemDetails且detail与message一致()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/test/business-rule", ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("业务规则被触发", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task 未处理异常返回500且不外泄内部细节()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/test/unhandled", ct);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(500, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("服务器内部错误", doc.RootElement.GetProperty("message").GetString());
        Assert.DoesNotContain("内部堆栈细节不应外泄", body);
    }

    /// <summary>
    /// 反向外溢检查：ProblemDetails 只接管"异常路径"与"端点内主动拒绝"，
    /// 认证管道产生的 401 仍是无 body 的空响应 —— 这保证改动没有波及前端契约的其余部分。
    /// </summary>
    [Fact]
    public async Task 认证失败仍是401空体_ProblemDetails不外溢到认证管道()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/api/chats", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(ct));
    }

    [Fact]
    public async Task 登录写操作经端点过滤器照常落审计()
    {
        await using var app = CreateApp(out var writer);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest("admin", "pwd"), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var entry = Assert.Single(writer.Entries);
        Assert.Equal("login", entry.Action);
        Assert.Equal("auth", entry.Category);
        Assert.Equal("POST", entry.Method);
        Assert.Equal("admin", entry.UserName);   // 登录时尚未认证，用户名取自请求体
        Assert.Equal(200, entry.StatusCode);
        Assert.True(entry.Success);
    }

    [Fact]
    public async Task 网关关闭时仍按OpenAI错误格式返回503()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/v1/models", ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("server_error", error.GetProperty("type").GetString());
        Assert.Contains("网关未启用", error.GetProperty("message").GetString());
    }

    // ---------- 组装最小 host ----------

    private static WebApplication CreateApp(out RecordingAuditWriter writer)
    {
        var recorder = new RecordingAuditWriter();
        writer = recorder;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddAuthentication(TestAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
        builder.Services.AddAuthorization();
        builder.Services.AddOpenApi();

        // 与生产一致：ProblemDetails 是唯一错误信封；绑定失败必须抛异常才拦得住
        builder.Services.AddProblemDetails();
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

        // 审计：字段推导走产品实现，落库换成内存收集器
        builder.Services.AddSingleton<IAuditLogWriter>(recorder);
        builder.Services.AddSingleton<AuditLogEndpointFilter>();
        builder.Services.AddSingleton<IAuditService, StubAuditService>();

        builder.Services.AddSingleton<IAuthService, StubAuthService>();
        builder.Services.AddSingleton<IUserService, StubUserService>();

        // 占位注册：RequestDelegateFactory 靠「类型是否可从 DI 解析」区分请求体与服务参数，
        // 未注册的接口参数会被当成 body 并对第二个 body 参数报错。
        // 本文件的 401 用例在授权阶段就被拦下、不会进入 handler，因此这里注册 null 实例即可，
        // 不必为十个接口各造一个桩。
        builder.Services.AddScoped<IChatService>(_ => null!);
        builder.Services.AddScoped<IRoleService>(_ => null!);
        builder.Services.AddScoped<IAiUsageService>(_ => null!);
        builder.Services.AddScoped<IEvalService>(_ => new EvalService(null!, null!, null!, null!));
        builder.Services.AddScoped<IDocumentService>(_ => null!);
        builder.Services.AddScoped<IKnowledgeBaseService>(_ => null!);
        builder.Services.AddScoped<IPermissionService>(_ => null!);
        builder.Services.AddScoped<IAgentToolService>(_ => null!);
        builder.Services.AddScoped<ISettingsService>(_ => null!);
        builder.Services.AddScoped<EmbeddingRebuildService>(_ => null!);
        builder.Services.AddScoped<SettingsEndpoints>(_ => null!);
        builder.Services.AddScoped<IHttpClientFactory>(_ => null!);
        builder.Services.AddSingleton(new LlmOptions());
        builder.Services.AddScoped<IHealthProbe>(_ => new StubHealthProbe());

        // 网关：只需 options + 未就绪的鉴权器，其余依赖在 503 短路前不会被触达
        builder.Services.AddScoped(_ => new GatewayEndpoints(
            Options.Create(new GatewayProtocolOptions()),
            new StubGatewayAuth(),
            null!, null!, null!, null!, null!, NullLogger<GatewayEndpoints>.Instance));

        var app = builder.Build();
        // 与生产管道一致：错误信封中间件在认证/授权之前
        app.UseMiddleware<ExceptionProblemMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOpenApi();
        app.MapAuditLogEndpoints();
        app.MapAuthEndpoints();
        app.MapGatewayEndpoints();
        app.MapChatEndpoints();
        app.MapUserEndpoints();
        app.MapRoleEndpoints();
        app.MapAiUsageEndpoints();
        app.MapEvalEndpoints();
        app.MapDocumentEndpoints();
        app.MapKnowledgeBaseEndpoints();
        app.MapAgentToolEndpoints();
        app.MapSettingsEndpoints();
        app.MapHealthEndpoints();

        // 仅供本文件断言错误信封的探针端点（不在 /api 下，不触发审计）
        app.MapGet("/test/bind", (int page = 1) => Results.Ok(new { page }));
        app.MapGet("/test/business-rule", ThrowBusinessRule);
        app.MapGet("/test/unhandled", ThrowUnhandled);
        return app;
    }

    private static IResult ThrowBusinessRule() => throw new BusinessRuleException("业务规则被触发");

    private static IResult ThrowUnhandled() => throw new InvalidOperationException("内部堆栈细节不应外泄");

    // ---------- 桩 ----------

    /// <summary>固定返回一份 degraded 报告：Detail 故意带上敏感片段，供“匿名不泄漏”断言用。</summary>
    private sealed class StubHealthProbe : IHealthProbe
    {
        public Task<HealthReport> CheckAsync(CancellationToken ct = default) => Task.FromResult(new HealthReport(
            "degraded", "ok", DateTime.UtcNow,
            [
                new("database", "healthy", 12, null),
                new("pgvector", "healthy", 8, "vector扩展=有、HNSW=有、全文GIN索引=有"),
                new("storage", "healthy", 3, "/app/storage"),
                new("llm", "degraded", 180,
                    "对话: 可达（HTTP 200，Online）；向量: 探活失败（Local）: connection refused")
            ]));
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";
        public const string UserHeader = "X-Test-User";
        public const string AdminHeader = "X-Test-Admin";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var name = Request.Headers[UserHeader].ToString();
            if (string.IsNullOrEmpty(name)) return Task.FromResult(AuthenticateResult.NoResult());

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, "7"),
                new(ClaimTypes.Name, name)
            };
            if (Request.Headers[AdminHeader].ToString() == "true")
                claims.Add(new Claim(ClaimTypes.Role, SystemRoles.Admin));

            var identity = new ClaimsIdentity(claims, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }

    private sealed class RecordingAuditWriter : IAuditLogWriter
    {
        public List<AuditLogEntry> Entries { get; } = [];

        public Task WriteAsync(AuditLogEntry entry, CancellationToken ct = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class StubAuditService : IAuditService
    {
        public Task RecordAsync(SysAuditLog log, CancellationToken ct = default) => Task.CompletedTask;

        public Task<AuditLogPageDto> QueryAsync(AuditLogQuery query, CancellationToken ct = default) =>
            Task.FromResult(new AuditLogPageDto([], 0, query.Page, query.PageSize, 0, 0));

        public Task RecordApprovalAsync(ToolApprovalLog log, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<ApprovalLogPageDto> QueryApprovalsAsync(
            ApprovalLogQuery query, CancellationToken ct = default) =>
            Task.FromResult(new ApprovalLogPageDto([], 0, query.Page, query.PageSize, 0, 0));
    }

    private sealed class StubAuthService : IAuthService
    {
        public Task<LoginResponse> LoginAsync(LoginRequest request) =>
            Task.FromResult(new LoginResponse(
                "token", 60, new CurrentUserDto(7, request.Username, request.Username, true, ["admin"])));
    }

    private sealed class StubUserService : IUserService
    {
        public Task<(List<UserDto> Items, int Total)> GetListAsync(string? keyword, int page, int pageSize) =>
            Task.FromResult<(List<UserDto>, int)>(([], 0));

        public Task<UserDto> CreateAsync(CreateUserRequest request) =>
            throw new NotSupportedException();

        public Task<UserDto> UpdateAsync(long id, UpdateUserRequest request) =>
            throw new NotSupportedException();

        public Task ResetPasswordAsync(long id, string newPassword) =>
            throw new NotSupportedException();

        public Task ChangePasswordAsync(long userId, string oldPassword, string newPassword) =>
            Task.CompletedTask;
    }

    private sealed class StubGatewayAuth : IGatewayAuthenticator
    {
        public bool IsReady => false;

        public Task<GatewayIdentity?> AuthenticateAsync(HttpContext http, CancellationToken ct) =>
            Task.FromResult<GatewayIdentity?>(null);
    }
}
