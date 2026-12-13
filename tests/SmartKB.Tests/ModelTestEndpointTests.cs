using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using SmartKB.Abstractions.Configuration;
using SmartKB.Api.Endpoints;
using SmartKB.Application.Dtos;

namespace SmartKB.Tests;

public class ModelTestEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static ModelTestRequest Request(string kind = "embedding", string mode = "Local", int dims = 1024) =>
        new(kind, mode, "http://model.test/v1", "test-model", dims);

    private static readonly ClaimsPrincipal Admin =
        new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "test"));

    private static SettingsEndpoints NewEndpoint(IHttpClientFactory factory, LlmOptions? options = null) =>
        new(null!, null!, factory, options ?? new());

    /// <summary>从 IResult 取响应体：成功 200 与校验失败 400 共用同一断言</summary>
    private static ModelTestResultDto Result(IResult action, int expectedStatus = 200)
    {
        Assert.Equal(expectedStatus, Assert.IsAssignableFrom<IStatusCodeHttpResult>(action).StatusCode);
        return Assert.IsType<ModelTestResultDto>(
            Assert.IsAssignableFrom<IValueHttpResult>(action).Value);
    }

    [Theory]
    [InlineData("chat", "对话")]
    [InlineData("embedding", "嵌入")]
    public async Task 缺少各自密钥时独立报错_不发起任何模型调用(string kind, string label)
    {
        var factory = new Factory(_ => throw new InvalidOperationException("不应调用"));
        var result = Result(await NewEndpoint(factory).Test(Request(kind, "Online"), Admin, Ct));
        Assert.False(result.Success);
        Assert.Equal(kind, result.Kind);
        Assert.Equal("missing_api_key", result.Code);
        Assert.Contains(label + "服务 API Key", result.Message);
        Assert.DoesNotContain(kind == "chat" ? "维度" : "对话服务", result.Message);
        Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public async Task 对话配置不可用不影响嵌入测试_只使用嵌入密钥()
    {
        string? key = null;
        var factory = new Factory(req =>
        {
            key = req.Headers.Authorization?.Parameter;
            return GoodEmbedding();
        });
        var baseline = new LlmOptions
        {
            Chat = new() { Mode = "Online", BaseUrl = "invalid-url", ApiKey = "" },
            Embedding = new() { ApiKey = "embedding-only-secret" }
        };
        var result = Result(await NewEndpoint(factory, baseline).Test(Request(), Admin, Ct));
        Assert.True(result.Success);
        Assert.Equal("embedding-only-secret", key);
        Assert.Equal("embedding", result.Kind);
        Assert.DoesNotContain("embedding-only-secret", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData(401, "authentication_failed")]
    [InlineData(403, "authentication_failed")]
    [InlineData(404, "not_found")]
    [InlineData(429, "rate_limited")]
    [InlineData(400, "request_rejected")]
    [InlineData(422, "request_rejected")]
    [InlineData(503, "service_unavailable")]
    [InlineData(418, "http_error")]
    [InlineData(0, "connection_failed")]
    public async Task 服务错误按类别返回_不回显原始异常或密钥(int status, string code)
    {
        var factory = new Factory(_ => throw new HttpRequestException("private-error-secret", null,
            status == 0 ? null : (HttpStatusCode)status));
        var result = Result(await NewEndpoint(factory).Test(Request(), Admin, Ct));
        Assert.False(result.Success);
        Assert.Equal(code, result.Code);
        Assert.StartsWith("嵌入测试失败", result.Message);
        Assert.DoesNotContain("private-error-secret", result.Message);
    }

    [Fact]
    public async Task 远程401返回测试失败_不是本机登录失效_不回显响应正文()
    {
        var factory = new Factory(_ => new(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("upstream-private-secret")
        });
        var result = Result(await NewEndpoint(factory).Test(Request(), Admin, Ct));
        Assert.Equal("authentication_failed", result.Code);
        Assert.DoesNotContain("upstream-private-secret", result.Message);
    }

    [Fact]
    public async Task 超时有独立原因_不会与维度错误混淆()
    {
        var factory = new Factory(_ => throw new TaskCanceledException("private-timeout"));
        var result = Result(await NewEndpoint(factory).Test(Request(), Admin, Ct));
        Assert.Equal("timeout", result.Code);
        Assert.Contains("20 秒", result.Message);
        Assert.DoesNotContain("维度", result.Message);
    }

    [Fact]
    public async Task 向量维度不符给出1024维原因()
    {
        var result = Result(await NewEndpoint(new Factory(_ => GoodEmbedding(768))).Test(Request(), Admin, Ct));
        Assert.False(result.Success);
        Assert.Equal("dimension_mismatch", result.Code);
        Assert.Contains("1024", result.Message);
        Assert.DoesNotContain("对话", result.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"data\":[]}")]
    [InlineData("not-json")]
    public async Task 非法响应返回分类错误_不返回原始内容(string payload)
    {
        var factory = new Factory(_ => new(HttpStatusCode.OK) { Content = new StringContent(payload) });
        var result = Result(await NewEndpoint(factory).Test(Request(), Admin, Ct));
        Assert.False(result.Success);
        Assert.Equal("invalid_response", result.Code);
    }

    [Fact]
    public async Task 表单维度校验失败属于嵌入配置错误_没有网络请求()
    {
        var factory = new Factory(_ => throw new InvalidOperationException("不应调用"));
        var result = Result(await NewEndpoint(factory).Test(Request(dims: 768), Admin, Ct), expectedStatus: 400);
        Assert.Equal("invalid_configuration", result.Code);
        Assert.StartsWith("嵌入测试失败", result.Message);
        Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public async Task 测试被客户端取消时继续传播取消()
    {
        var factory = new Factory(_ => GoodEmbedding());
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewEndpoint(factory).Test(Request(), Admin, cancelled.Token));
    }

    private static HttpResponseMessage GoodEmbedding(int dimensions = 1024) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { data = new[] { new { index = 0, embedding = Enumerable.Repeat(0.1f, dimensions).ToArray() } } })
    };

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Calls++;
            return new HttpClient(new Handler(respond));
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }
}
