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
using SmartKB.Api.Gateway;
using SmartKB.Api.Mcp;

namespace SmartKB.Hosting.Tests;

/// <summary>
/// MCP Server 的接入护栏（最小 host，不连数据库/Aspire）：
/// 1. 默认关闭时 /mcp 根本不存在（404），不留可达面；
/// 2. 开启后未鉴权 401，且错误体是统一的 RFC 9110 ProblemDetails；
/// 3. 带有效身份时完成 MCP initialize + tools/list，暴露 search_knowledge 与 query_ledger 两个工具。
/// </summary>
public sealed class McpEndpointTests
{
    private sealed class FakeGatewayAuthenticator(GatewayIdentity? identity) : IGatewayAuthenticator
    {
        public bool IsReady => identity is not null;
        public Task<GatewayIdentity?> AuthenticateAsync(HttpContext http, CancellationToken ct)
            => Task.FromResult(identity);
    }

    private static async Task<WebApplication> StartHostAsync(bool enabled, GatewayIdentity? identity)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mcp:ServerEnabled"] = enabled ? "true" : "false"
        });
        builder.Services.AddProblemDetails();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IGatewayAuthenticator>(new FakeGatewayAuthenticator(identity));
        builder.Services.AddSmartKmMcp();

        var app = builder.Build();
        app.UseSmartKmMcp(builder.Configuration);
        app.MapSmartKmMcp(builder.Configuration);
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(
        HttpClient client, string body, string? sessionId = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (sessionId is not null) req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        return await client.SendAsync(req, TestContext.Current.CancellationToken);
    }

    /// <summary>从 JSON 或 SSE 响应里取出第一条 JSON-RPC 消息。</summary>
    private static async Task<JsonDocument> ReadRpcAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var line = text.Split('\n').FirstOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal));
            text = line?[5..].Trim() ?? "{}";
        }
        return JsonDocument.Parse(text);
    }

    [Fact]
    public async Task DisabledByDefault_McpRouteIsAbsent()
    {
        await using var app = await StartHostAsync(enabled: false, new GatewayIdentity(1, "admin", true));
        var response = await PostJsonAsync(app.GetTestClient(), "{}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task WithoutAuth_Returns401ProblemDetails()
    {
        await using var app = await StartHostAsync(enabled: true, identity: null);
        var response = await PostJsonAsync(app.GetTestClient(), "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(401, doc.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task WithAuth_ExposesKnowledgeAndLedgerTools()
    {
        await using var app = await StartHostAsync(enabled: true, new GatewayIdentity(1, "svc", true));
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-key");

        var init = await PostJsonAsync(client, """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":
             {"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}
            """);
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        init.Headers.TryGetValues("Mcp-Session-Id", out var sid);
        var sessionId = sid?.FirstOrDefault();

        var list = await PostJsonAsync(client, """
            {"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
            """, sessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var doc = await ReadRpcAsync(list);
        var names = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("search_knowledge", names);
        Assert.Contains("query_ledger", names);
    }
}
