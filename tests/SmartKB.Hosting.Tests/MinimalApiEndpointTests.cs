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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Ingestion;
using SmartKB.Abstractions.Persistence;
using SmartKB.Abstractions.Tools;
using SmartKB.AI.Ingestion;
using SmartKB.AI.Tools;
using SmartKB.Api;
using SmartKB.Api.Audit;
using SmartKB.Api.Endpoints;
using SmartKB.Api.Gateway;
using SmartKB.Api.Health;
using SmartKB.Api.Problems;
using SmartKB.Application;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.Infrastructure;
using SmartKB.Infrastructure.Persistence;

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
    [InlineData("POST", "/api/eval/answer-runs")]
    [InlineData("GET", "/api/eval/answer-runs")]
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
    public async Task ProtectedEndpoints_Return401WithoutToken(string method, string path)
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
    public async Task OpenApi_GeneratesDocumentWithoutMvc()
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

    // 审计端点不带尾斜杠即可命中且管理员返回分页内容。
    [Fact]
    public async Task AuditEndpoint_ReturnsPagedResultsToAdminWithoutTrailingSlash()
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

    // 评测接口拒绝非管理员且写操作留审计。
    [Theory]
    [InlineData("GET", "/api/eval/cases")]
    [InlineData("POST", "/api/eval/cases")]
    [InlineData("DELETE", "/api/eval/cases/1")]
    [InlineData("POST", "/api/eval/runs")]
    [InlineData("GET", "/api/eval/runs")]
    [InlineData("POST", "/api/eval/answer-runs")]
    [InlineData("GET", "/api/eval/answer-runs")]
    public async Task EvaluationEndpoints_RequireAdminAndAuditWrites(string method, string path)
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

    // 非管理员访问审计端点时返回 403，ProblemDetails 包含前端所需的 message。
    [Fact]
    public async Task AuditEndpoint_Returns403ProblemDetailsWithMessageForNonAdmin()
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

    // 匿名健康端点只回精简版，不带任何诊断细节。
    [Fact]
    public async Task AnonymousHealth_OmitsDiagnosticDetails()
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

    // 完整健康报告管理员可见且含诊断细节。
    [Fact]
    public async Task HealthReport_IncludesDetailsForAdmin()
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

    // 完整健康报告拒绝非管理员。
    [Fact]
    public async Task HealthReport_RejectsNonAdmins()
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

    // 参数绑定失败返回 400ProblemDetails。
    [Fact]
    public async Task BindingFailure_Returns400ProblemDetails()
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

    // 业务规则异常返回 400ProblemDetails 且 detail 与 message 一致。
    [Fact]
    public async Task BusinessRuleViolation_Returns400WithMatchingDetailAndMessage()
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

    // 未处理异常返回 500 且不外泄内部细节。
    [Fact]
    public async Task UnhandledException_Returns500WithoutInternalDetails()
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
    public async Task AuthenticationFailure_Returns401WithEmptyBody()
    {
        await using var app = CreateApp(out _);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/api/chats", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(ct));
    }

    // 登录写操作经端点过滤器照常落审计。
    [Fact]
    public async Task Login_RecordsAuditThroughEndpointFilter()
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

    // 网关关闭时仍按 OpenAI 错误格式返回 503。
    [Fact]
    public async Task DisabledGateway_Returns503WithOpenAiError()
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

    // 工具校验先鉴权再返回字段错误且不写入。
    [Fact]
    public async Task ToolValidation_AuthorizesBeforeReportingFieldErrorsAndSkipsWrites()
    {
        await using var app = CreateApp(out _);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "tester");
        var invalid = new { displayName = " ", urlTemplate = new string('x', 1001) };
        using var denied = await client.PostAsJsonAsync("/api/agent-tools", invalid, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        client.DefaultRequestHeaders.Add(TestAuthHandler.AdminHeader, "true");
        using var response = await client.PostAsJsonAsync("/api/agent-tools", invalid, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var errors = problem.GetProperty("errors");
        Assert.Equal("显示名称须在 1–128 字之间", problem.GetProperty("message").GetString());
        Assert.Equal(problem.GetProperty("message").GetString(), errors.GetProperty("displayName")[0].GetString());
        Assert.Contains("1000", errors.GetProperty("urlTemplate")[0].GetString());
        Assert.Empty((await client.GetFromJsonAsync<AgentToolDto[]>("/api/agent-tools", ct))!);
    }

    // 新建工具可在后续请求中查到，只有写操作记录审计。
    [Fact]
    public async Task ToolEndpoints_PersistAcrossRequestsAndAuditOnlyWrites()
    {
        await using var app = CreateApp(out var writer);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "admin");
        client.DefaultRequestHeaders.Add(TestAuthHandler.AdminHeader, "true");
        var dto = new AgentToolUpsertDto("query_device", "查询设备", "查询设备详情", "GET",
            "https://erp.internal/api/ping", null, "[]", null, null, null, null, 8, 4000, true, 0);
        using var response = await client.PostAsJsonAsync("/api/agent-tools", dto, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<AgentToolDto>(ct);
        var tool = await client.GetFromJsonAsync<AgentToolDto>($"/api/agent-tools/{created!.Id}", ct);
        Assert.Equal(dto.Name, tool!.Name);
        Assert.Equal("create_tool", Assert.Single(writer.Entries).Action);
    }

    // 工具参数数组包含非对象时返回 400 且不落库。
    [Theory]
    [InlineData("[1]")]
    [InlineData("[null]")]
    public async Task ToolParameters_RejectNonObjectEntriesWithoutSaving(string parametersJson)
    {
        await using var app = CreateApp(out _);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "admin");
        client.DefaultRequestHeaders.Add(TestAuthHandler.AdminHeader, "true");
        var dto = new AgentToolUpsertDto("query_device", "查询设备", "设备详情", "GET",
            "https://erp.internal/api/ping", null, parametersJson, null, null, null, null, 8, 4000, true, 0);
        using var response = await client.PostAsJsonAsync("/api/agent-tools", dto, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("参数定义第 1 项必须是 JSON 对象", problem.GetProperty("message").GetString());
        Assert.Empty((await client.GetFromJsonAsync<AgentToolDto[]>("/api/agent-tools", ct))!);
    }

    // 上传只读取 metadataJson 字段，上传和重试均记录审计。
    [Theory]
    [InlineData("metadataJson", """{"year":2026}""")]
    [InlineData("metadata", "{}")]
    [InlineData(null, "{}")]
    public async Task DocumentUpload_ReadsOnlyMetadataJsonAndAuditsRetries(string? fieldName, string expectedMetadataJson)
    {
        await using var app = CreateApp(out var writer);
        var ct = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("smartkb-http-");
        try
        {
            app.Configuration["SmartKB:FileStoragePath"] = temp.FullName;
            await app.StartAsync(ct);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "admin");
            client.DefaultRequestHeaders.Add(TestAuthHandler.AdminHeader, "true");
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SmartKbDbContext>();
            db.KnowledgeBases.Add(new KnowledgeBase { Id = 10, Name = "上传测试" });
            await db.SaveChangesAsync(ct);

            const string path = "/api/kbs/10/documents";
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("hello"), "file", "sample.txt");
            if (fieldName is not null)
                form.Add(new StringContent("""{"year":2026}"""), fieldName);
            using var upload = await client.PostAsync(path, form, ct);
            upload.EnsureSuccessStatusCode();
            var result = await upload.Content.ReadFromJsonAsync<DocumentDto>(ct);
            var saved = await db.Documents.SingleAsync(d => d.Id == result!.Id, ct);
            Assert.Equal(7, saved.UploadedBy);
            Assert.Equal(expectedMetadataJson, saved.MetadataJson);
            Assert.Equal("hello", await File.ReadAllTextAsync(saved.FilePath, ct));

            saved.Status = DocumentStatus.Failed;
            await db.SaveChangesAsync(ct);
            using var retry = await client.PostAsync($"{path}/{saved.Id}/retry", null, ct);
            retry.EnsureSuccessStatusCode();
            var response = await retry.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("已重新排队处理", response.GetProperty("message").GetString());
            Assert.Equal(["upload_document", "retry_document"], writer.Entries.Select(e => e.Action));
        }
        finally { temp.Delete(recursive: true); }
    }

    // 文档管理角色不足或缺少库授权时优先拒绝。
    [Fact]
    public async Task DocumentManagement_RejectsMissingRoleOrKnowledgeBaseGrantFirst()
    {
        await using var app = CreateApp(out _);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "reader");
        const string path = "/api/kbs/10/documents/5/grants";
        using var read = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        using var write = await client.PutAsJsonAsync(path, new SetDocumentGrantsDto([], []), ct);
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);

        client.DefaultRequestHeaders.Add(TestAuthHandler.ManagerHeader, "true");
        using var manager = await client.PutAsJsonAsync(path, new SetDocumentGrantsDto([999], []), ct);
        Assert.Equal(HttpStatusCode.Forbidden, manager.StatusCode);
        var problem = await manager.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("无权管理知识库 10", problem.GetProperty("message").GetString());
    }

    // 配置接口在参数校验前拒绝非系统管理员。
    [Theory]
    [InlineData("GET", "")]
    [InlineData("PUT", "")]
    [InlineData("POST", "/reset")]
    [InlineData("POST", "/models/test")]
    [InlineData("POST", "/models/rebuild")]
    [InlineData("POST", "/models/cancel")]
    public async Task SettingsEndpoints_RejectNonAdminsBeforeValidation(string method, string suffix)
    {
        await using var app = CreateApp(out _);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "manager");
        client.DefaultRequestHeaders.Add(TestAuthHandler.ManagerHeader, "true");
        using var request = new HttpRequestMessage(new HttpMethod(method), "/api/settings" + suffix);
        if (method == "PUT") request.Content = JsonContent.Create(new { });
        if (suffix == "/models/test") request.Content = JsonContent.Create(new ModelTestRequest("bad", "", "", ""));
        using var response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(ProblemResponse.ForbiddenMessage, problem.GetProperty("message").GetString());
    }

    // 配置保存重置及模型命令保留响应和审计契约。
    [Fact]
    public async Task SettingsAndModelCommands_PreserveResponsesAndAuditRecords()
    {
        await using var app = CreateApp(out var audit);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "admin");
        client.DefaultRequestHeaders.Add(TestAuthHandler.AdminHeader, "true");
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartKbDbContext>();
        db.Chunks.Add(new KbChunk { Content = "已有向量" });
        await db.SaveChangesAsync(ct);

        const string path = "/api/settings";
        var updates = new Dictionary<string, object> { ["rag.top_k"] = 12, ["llm.embedding.model"] = "pending-model" };
        using var save = await client.PutAsJsonAsync(path, updates, ct);
        save.EnsureSuccessStatusCode();
        var saved = await save.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(12, saved.GetProperty("effective").GetProperty("topK").GetInt32());
        var all = await client.GetFromJsonAsync<SettingsResponse>(path, ct);
        Assert.Equal("pending", all!.EmbeddingRebuild!.Status);
        Assert.NotEqual("pending-model", all.Llm.EmbeddingModel);
        using var cancel = await client.PostAsync(path + "/models/cancel", null, ct);
        cancel.EnsureSuccessStatusCode();
        using var reset = await client.PostAsync(path + "/reset", null, ct);
        Assert.Equal(RagDefaults.Instance.TopK, (await reset.Content.ReadFromJsonAsync<RagSettings>(ct))!.TopK);
        using var retry = await client.PutAsJsonAsync(path, updates, ct);
        retry.EnsureSuccessStatusCode();
        using var queue = await client.PostAsync(path + "/models/rebuild", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, queue.StatusCode);
        Assert.Equal("queued", (await client.GetFromJsonAsync<SettingsResponse>(path, ct))!.EmbeddingRebuild!.Status);
        using var probe = await client.PostAsJsonAsync(path + "/models/test",
            new ModelTestRequest("embedding", "Local", "http://model.test/v1", "other"), ct);
        Assert.True((await probe.Content.ReadFromJsonAsync<ModelTestResultDto>(ct))!.Success);
        Assert.Equal(["update_settings", "cancel_embedding_rebuild", "reset_settings", "update_settings",
            "rebuild_embedding", "test_model"], audit.Entries.Select(e => e.Action));
    }

    // 配置重复键与模型测试错误保留各自的响应格式。
    [Fact]
    public async Task DuplicateSettingsAndModelErrors_PreserveResponseFormats()
    {
        await using var app = CreateApp(out _);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "admin");
        client.DefaultRequestHeaders.Add(TestAuthHandler.AdminHeader, "true");
        using var empty = await client.PutAsJsonAsync("/api/settings", new { }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        var original = await empty.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("Business Rule Violation", original.GetProperty("title").GetString());
        Assert.Equal("没有需要更新的配置项", original.GetProperty("message").GetString());
        Assert.Equal("没有需要更新的配置项", original.GetProperty("detail").GetString());
        Assert.False(original.TryGetProperty("errors", out _));
        using var duplicate = await client.PutAsJsonAsync("/api/settings",
            new Dictionary<string, int> { ["rag.top_k"] = 10, ["RAG.TOP_K"] = 20 }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        var problem = await duplicate.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Contains("重复", problem.GetProperty("errors").GetProperty("updates")[0].GetString());
        const string path = "/api/settings/models/test";
        var input = new ModelTestRequest("embedding", "Online", "http://model.test/v1", "embed");
        using var invalidKind = await client.PostAsJsonAsync(path, input with { Kind = "other" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalidKind.StatusCode);
        var error = await invalidKind.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("模型类型须为 chat 或 embedding", error.GetProperty("message").GetString());
        using var invalid = await client.PostAsJsonAsync(path, input with { Dimensions = 768 }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid_configuration", (await invalid.Content.ReadFromJsonAsync<ModelTestResultDto>(ct))!.Code);
        using var missingKey = await client.PostAsJsonAsync(path, input, ct);
        Assert.Equal(HttpStatusCode.OK, missingKey.StatusCode);
        Assert.Equal("missing_api_key", (await missingKey.Content.ReadFromJsonAsync<ModelTestResultDto>(ct))!.Code);
        var all = await client.GetFromJsonAsync<SettingsResponse>("/api/settings", ct);
        Assert.All(all!.Items, item => Assert.Equal("default", item.Source));
    }

    // 知识库角色粗筛和对象级授权分别生效，管理者只能操作自己管理的库。
    [Fact]
    public async Task KnowledgeBaseManagement_EnforcesRoleAndResourcePermissions()
    {
        await using var app = CreateApp(out var audit);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "builder");
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartKbDbContext>();
        db.Users.AddRange(new User { Id = 7, Username = "builder" }, new User { Id = 8, Username = "reader" });
        db.KnowledgeBases.Add(new KnowledgeBase { Id = 10, Name = "其他库" });
        db.Permissions.Add(new KbPermission { Id = 15, KbId = 10, UserId = 8, Level = PermissionLevel.Manage });
        await db.SaveChangesAsync(ct);

        var input = new SaveKnowledgeBaseRequest("我的库", null, "[]", false);
        using var denied = await client.PostAsJsonAsync("/api/kbs", input, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Add(TestAuthHandler.ManagerHeader, "true");
        using var create = await client.PostAsJsonAsync("/api/kbs", input, ct);
        create.EnsureSuccessStatusCode();
        var kb = await create.Content.ReadFromJsonAsync<KnowledgeBaseDto>(ct);
        Assert.Equal(kb!.Id, Assert.Single((await client.GetFromJsonAsync<KnowledgeBaseDto[]>("/api/kbs", ct))!).Id);
        using var update = await client.PutAsJsonAsync($"/api/kbs/{kb.Id}", input with { Name = "改名" }, ct);
        update.EnsureSuccessStatusCode();
        using var delete = await client.DeleteAsync($"/api/kbs/{kb.Id}", ct);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);

        using var foreign = await client.PutAsJsonAsync("/api/kbs/10", input with { FieldSchemaJson = "{" }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using var list = await client.GetAsync("/api/kbs/10/permissions", ct);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        using var self = await client.PostAsJsonAsync("/api/kbs/permissions",
            new GrantPermissionRequest(10, 7, null, PermissionLevel.Manage), ct);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        using var revoke = await client.DeleteAsync("/api/kbs/permissions/15", ct);
        Assert.Equal(HttpStatusCode.Forbidden, revoke.StatusCode);
        Assert.Equal(8, (await db.Permissions.AsNoTracking().SingleAsync(p => p.KbId == 10, ct)).UserId);
        Assert.Equal(["create_kb", "update_kb"], audit.Entries.Select(e => e.Action));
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
        builder.Services.AddScoped<IEvalService>(_ => new EvalService(null!, null!, null!, null!));
        builder.Services.AddScoped<IChatService>(_ => null!);
        builder.Services.AddScoped<IRoleService>(_ => null!);
        builder.Services.AddScoped<IAiUsageService>(_ => null!);
        // 真实调度管线与 Store，共享当前测试的内存库，每次请求各自创建 DbContext。
        var database = $"cqrs-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<SmartKbDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUser, CurrentUser>();
        builder.Services.AddScoped<IKbAccessGuard, KbAccessGuard>();
        builder.Services.AddScoped<IPermissionStore, PermissionStore>();
        builder.Services.AddScoped<IKnowledgeBaseStore, KnowledgeBaseStore>();
        builder.Services.AddScoped<IDocumentStore, DocumentStore>();
        builder.Services.AddSingleton<IDocumentQueue, DocumentQueue>();
        builder.Services.AddScoped<IAgentToolStore, AgentToolStore>();
        builder.Services.AddScoped<IUserStore, UserStore>();
        builder.Services.AddScoped<IRoleStore, RoleStore>();
        builder.Services.AddSingleton<AgentToolCache>();
        builder.Services.AddScoped<IAgentToolCacheInvalidator, AgentToolRegistry>();
        builder.Services.AddScoped<IHttpToolExecutor>(_ => throw new InvalidOperationException("禁止真实上游调用"));
        builder.Services.AddApplicationCqrs();
        builder.Services.AddScoped<ISettingsStore, SettingsStore>();
        builder.Services.AddScoped<IEmbeddingRebuildStore, EmbeddingRebuildStore>();
        builder.Services.AddSingleton<SettingsCache>();
        builder.Services.AddScoped<SettingsService>();
        builder.Services.AddSingleton<IModelConnectionTester, StubModelTester>();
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

    private sealed class StubModelTester : IModelConnectionTester
    {
        public Task<ModelProbeOutcome> TestAsync(string kind, LlmOptions options, CancellationToken ct) =>
            Task.FromResult(ModelProbeOutcome.Success);
    }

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
        public const string ManagerHeader = "X-Test-Manager";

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
            if (Request.Headers[ManagerHeader].ToString() == "true")
                claims.Add(new Claim(ClaimTypes.Role, SystemRoles.KbManager));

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
