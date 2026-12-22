using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SmartKB.Api.ApiDocs;

namespace SmartKB.Hosting.Tests;

/// <summary>
/// API 文档（OpenAPI JSON + Scalar UI）默认关闭；开启后强制 Basic 鉴权。
/// 覆盖：关闭不映射、缺凭据拒绝启动、未带/错凭据 401、正确凭据可访问、大小写绕过拦截。
/// </summary>
public class ApiDocsHostingTests
{
    private static WebApplication CreateApp(ApiDocsOptions options)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddOpenApi();
        var app = builder.Build();
        app.MapApiDocs(options);
        return app;
    }

    // 默认关闭时不映射文档端点。
    [Fact]
    public async Task ApiDocs_OmitRoutesByDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateApp(new ApiDocsOptions());
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/scalar", ct)).StatusCode);
    }

    // 开启但缺少凭据时拒绝启动。
    [Fact]
    public void Startup_RejectsEnabledDocsWithoutCredentials()
    {
        var options = new ApiDocsOptions { Enabled = true, Username = "docs", Password = " " };
        var ex = Assert.Throws<InvalidOperationException>(() => CreateApp(options));
        Assert.Contains("ApiDocs", ex.Message);
    }

    // 未提供凭据时返回 401，并提示使用 Basic 认证。
    [Theory]
    [InlineData("/openapi/v1.json")]
    [InlineData("/scalar")]
    [InlineData("/scalar/")]
    [InlineData("/OPENAPI/v1.json")]
    [InlineData("/Scalar")]
    public async Task ApiDocs_ChallengeMissingCredentialsWithBasicAuth(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateApp(new ApiDocsOptions { Enabled = true, Username = "docs", Password = "p@ss" });
        await app.StartAsync(ct);
        using var client = CreateClient(app);

        using var response = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Basic", challenge.Scheme);
    }

    // 错误凭据返回 401，正确凭据可访问 JSON 与 UI。
    [Fact]
    public async Task ApiDocs_RequireValidCredentialsForJsonAndUi()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateApp(new ApiDocsOptions { Enabled = true, Username = "docs", Password = "p@ss" });
        await app.StartAsync(ct);
        // 不自动跟随重定向：.NET HttpClient 跟随时会剥掉 Authorization；
        // 真实浏览器/curl 对同源 Basic 会重发凭据，这里拆开验证 302 与落地页。
        using var client = CreateClient(app);

        client.DefaultRequestHeaders.Authorization = Basic("docs", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/scalar/", ct)).StatusCode);

        client.DefaultRequestHeaders.Authorization = Basic("docs", "p@ss");

        using var jsonResponse = await client.GetAsync("/openapi/v1.json", ct);
        Assert.Equal(HttpStatusCode.OK, jsonResponse.StatusCode);
        using var json = JsonDocument.Parse(await jsonResponse.Content.ReadAsStringAsync(ct));
        Assert.True(json.RootElement.TryGetProperty("paths", out _));

        // /scalar 只是 302 到 /scalar/（相对路径），落地页与静态脚本同属 /scalar 前缀
        using var redirect = await client.GetAsync("/scalar", ct);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal("scalar/", redirect.Headers.Location?.OriginalString);

        using var uiResponse = await client.GetAsync("/scalar/", ct);
        Assert.Equal(HttpStatusCode.OK, uiResponse.StatusCode);
        Assert.Contains("text/html", uiResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("scalar", await uiResponse.Content.ReadAsStringAsync(ct), StringComparison.OrdinalIgnoreCase);

        using var scriptResponse = await client.GetAsync("/scalar/scalar.js", ct);
        Assert.Equal(HttpStatusCode.OK, scriptResponse.StatusCode);
        Assert.Contains("javascript", scriptResponse.Content.Headers.ContentType?.MediaType);
    }

    // 非文档路径不受文档鉴权影响。
    [Fact]
    public async Task DocsAuthentication_LeavesOtherRoutesUnaffected()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddOpenApi();
        await using var app = builder.Build();
        app.MapGet("/ping", () => "pong");
        app.MapApiDocs(new ApiDocsOptions { Enabled = true, Username = "docs", Password = "p@ss" });
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal("pong", await client.GetStringAsync("/ping", ct));
    }

    private static AuthenticationHeaderValue Basic(string username, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    private static HttpClient CreateClient(WebApplication app) =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Urls.Single()),
        };
}
