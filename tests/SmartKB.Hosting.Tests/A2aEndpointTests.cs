using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Persistence;
using SmartKB.Api.A2a;
using SmartKB.Api.Gateway;

namespace SmartKB.Hosting.Tests;

/// <summary>
/// A2A Server 的接入护栏（最小 host，不连数据库/Aspire）：
/// 1. 默认关闭时公开卡片与 /a2a 都不存在（404），不留可达面；
/// 2. 开启后公开卡片匿名可读，且绝不含任何知识库清单；
/// 3. /a2a 未鉴权 401（统一 ProblemDetails）；
/// 4. 同一端点、不同身份：GetExtendedAgentCard 返回不同可见范围，SendMessage 范围按身份裁剪。
/// </summary>
public sealed class A2aEndpointTests
{
    private sealed class FakeGatewayAuthenticator(GatewayIdentity? identity) : IGatewayAuthenticator
    {
        public bool IsReady => identity is not null;
        public Task<GatewayIdentity?> AuthenticateAsync(HttpContext http, CancellationToken ct)
            => Task.FromResult(identity);
    }

    /// <summary>按身份给出不同可见知识库；模拟"管理员全部 / 用户仅授权 10 / 无授权空"。</summary>
    private sealed class FakeA2aRuntime : IA2aAgentRuntime
    {
        public string? LastAnswerScope { get; private set; }

        public Task<(List<long>? Accessible, List<KnowledgeBaseBrief> Briefs, bool IsAdmin)> ResolveScopeAsync(
            GatewayIdentity identity, CancellationToken ct)
        {
            if (identity.IsAdmin)
                return Task.FromResult<(List<long>?, List<KnowledgeBaseBrief>, bool)>(
                    (null, [new(10, "设备库"), new(20, "合同库")], true));
            if (identity.UserId == 2)
                return Task.FromResult<(List<long>?, List<KnowledgeBaseBrief>, bool)>(
                    ([10L], [new(10, "设备库")], false));
            return Task.FromResult<(List<long>?, List<KnowledgeBaseBrief>, bool)>(([], [], false));
        }

        public Task<string> AnswerAsync(
            GatewayIdentity identity, List<long>? accessible, string question, CancellationToken ct)
        {
            LastAnswerScope = accessible is null ? "all" : string.Join(",", accessible);
            return Task.FromResult($"范围={LastAnswerScope}；问题={question}");
        }
    }

    private static async Task<WebApplication> StartHostAsync(bool enabled, GatewayIdentity? identity,
        FakeA2aRuntime? runtime = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["A2a:ServerEnabled"] = enabled ? "true" : "false",
            ["A2a:PublicBaseUrl"] = "https://kb.example.com"
        });
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton<IGatewayAuthenticator>(new FakeGatewayAuthenticator(identity));
        builder.Services.AddSingleton<IA2aAgentRuntime>(runtime ?? new FakeA2aRuntime());
        builder.Services.Configure<A2aOptions>(builder.Configuration.GetSection(A2aOptions.SectionName));

        var app = builder.Build();
        app.UseSmartKmA2a(builder.Configuration);
        app.MapSmartKmA2a(builder.Configuration);
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpResponseMessage> RpcAsync(HttpClient client, string body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/a2a")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        return await client.SendAsync(req, TestContext.Current.CancellationToken);
    }

    private static void Authorize(HttpClient client) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-key");

    [Fact]
    public async Task DisabledByDefault_BothRoutesAreAbsent()
    {
        await using var app = await StartHostAsync(false, new GatewayIdentity(1, "admin", true));
        var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync("/.well-known/agent-card.json", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await RpcAsync(client, "{}")).StatusCode);
    }

    [Fact]
    public async Task PublicCard_AnonymousReadable_AndLeaksNoKnowledgeBases()
    {
        await using var app = await StartHostAsync(true, null);
        var resp = await app.GetTestClient().GetAsync(
            "/.well-known/agent-card.json", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("public, max-age=300", resp.Headers.CacheControl?.ToString());

        var body = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("1.0", doc.RootElement.GetProperty("supportedInterfaces")[0]
            .GetProperty("protocolVersion").GetString());
        Assert.True(doc.RootElement.GetProperty("capabilities").GetProperty("extendedAgentCard").GetBoolean());
        Assert.DoesNotContain("x-smartkb-visible-kbs", body);
        Assert.DoesNotContain("设备库", body);
        Assert.DoesNotContain("合同库", body);
    }

    [Fact]
    public async Task WithoutAuth_Returns401ProblemDetails()
    {
        await using var app = await StartHostAsync(true, null);
        var resp = await RpcAsync(app.GetTestClient(), """{"jsonrpc":"2.0","id":1,"method":"GetExtendedAgentCard"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(401, doc.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task ExtendedCard_ScopeDiffersByIdentity()
    {
        await using var adminApp = await StartHostAsync(true, new GatewayIdentity(1, "admin", true));
        var adminClient = adminApp.GetTestClient();
        Authorize(adminClient);
        using var adminDoc = JsonDocument.Parse(
            await (await RpcAsync(adminClient, """{"jsonrpc":"2.0","id":1,"method":"GetExtendedAgentCard"}"""))
                .Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var adminExt = adminDoc.RootElement.GetProperty("result").GetProperty("x-smartkb-visible-kbs");
        Assert.True(adminExt.GetProperty("all").GetBoolean());

        await using var userApp = await StartHostAsync(true, new GatewayIdentity(2, "u", false));
        var userClient = userApp.GetTestClient();
        Authorize(userClient);
        using var userDoc = JsonDocument.Parse(
            await (await RpcAsync(userClient, """{"jsonrpc":"2.0","id":1,"method":"GetExtendedAgentCard"}"""))
                .Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var userKbs = userDoc.RootElement.GetProperty("result")
            .GetProperty("x-smartkb-visible-kbs").GetProperty("kbs").EnumerateArray().ToList();
        Assert.Single(userKbs);
        Assert.Equal(10L, userKbs[0].GetProperty("id").GetInt64());

        await using var noPermApp = await StartHostAsync(true, new GatewayIdentity(3, "n", false));
        var noPermClient = noPermApp.GetTestClient();
        Authorize(noPermClient);
        using var noPermDoc = JsonDocument.Parse(
            await (await RpcAsync(noPermClient, """{"jsonrpc":"2.0","id":1,"method":"GetExtendedAgentCard"}"""))
                .Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var noPermExt = noPermDoc.RootElement.GetProperty("result").GetProperty("x-smartkb-visible-kbs");
        Assert.False(noPermExt.GetProperty("all").GetBoolean());
        Assert.Equal(0, noPermExt.GetProperty("kbs").GetArrayLength());
    }

    [Fact]
    public async Task SendMessage_UsesIdentityScope_IgnoresParamsKbId()
    {
        var runtime = new FakeA2aRuntime();
        await using var app = await StartHostAsync(true, new GatewayIdentity(2, "u", false), runtime);
        var client = app.GetTestClient();
        Authorize(client);

        // 请求里试图塞 kb_id=20 扩大范围，但服务端只认身份算出的 [10]
        var resp = await RpcAsync(client, """
            {"jsonrpc":"2.0","id":1,"method":"SendMessage","params":
             {"message":{"role":"ROLE_USER","parts":[{"text":"设备怎么用"}]},"kb_id":20}}
            """);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var text = doc.RootElement.GetProperty("result").GetProperty("message")
            .GetProperty("parts")[0].GetProperty("text").GetString();
        Assert.Equal("范围=10；问题=设备怎么用", text);
        Assert.Equal("ROLE_AGENT", doc.RootElement.GetProperty("result")
            .GetProperty("message").GetProperty("role").GetString());
    }

    [Fact]
    public async Task UnknownMethod_ReturnsJsonRpcMethodNotFoundError()
    {
        await using var app = await StartHostAsync(true, new GatewayIdentity(1, "admin", true));
        var client = app.GetTestClient();
        Authorize(client);
        var resp = await RpcAsync(client, """{"jsonrpc":"2.0","id":9,"method":"NoSuchMethod"}""");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task SendMessage_MissingTextPart_ReturnsInvalidParams()
    {
        await using var app = await StartHostAsync(true, new GatewayIdentity(1, "admin", true));
        var client = app.GetTestClient();
        Authorize(client);
        var resp = await RpcAsync(client, """{"jsonrpc":"2.0","id":9,"method":"SendMessage","params":{"message":{"parts":[]}}}""");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }
}
