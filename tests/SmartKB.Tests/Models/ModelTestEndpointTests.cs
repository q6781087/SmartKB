using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI;
using SmartKB.Application.Features.Settings;
using SmartKB.Application.Dtos;

namespace SmartKB.Tests.Models;

public class ModelTestEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static ModelTestRequest Request(string kind = "embedding", string mode = "Local", int dims = 1024) =>
        new(kind, mode, "http://model.test/v1", "test-model", dims);

    private static async Task<ModelTestResultDto> ProbeAsync(
        IHttpClientFactory factory, ModelTestRequest input, CancellationToken ct, LlmOptions? options = null)
    {
        var handler = new TestModelConnectionHandler(new ModelConnectionTester(factory),
            options ?? new(), new FakeCurrentUser(1, isAdmin: true));
        return await handler.HandleAsync(new TestModelConnectionCommand(input), ct);
    }

    // 缺少各自密钥时独立报错，不发起任何模型调用。
    [Theory]
    [InlineData("chat", "对话")]
    [InlineData("embedding", "嵌入")]
    public async Task MissingKeys_ReportIndependentErrorsWithoutModelCalls(string kind, string label)
    {
        var factory = new Factory(_ => throw new InvalidOperationException("不应调用"));
        var result = await ProbeAsync(factory, Request(kind, "Online"), Ct);
        Assert.False(result.Success);
        Assert.Equal(kind, result.Kind);
        Assert.Equal("missing_api_key", result.Code);
        Assert.Contains(label + "服务 API Key", result.Message);
        Assert.DoesNotContain(kind == "chat" ? "维度" : "对话服务", result.Message);
        Assert.Equal(0, factory.Calls);
    }

    // 对话配置不可用不影响嵌入测试，只使用嵌入密钥。
    [Fact]
    public async Task EmbeddingTest_UsesOnlyEmbeddingKeyWhenChatIsUnavailable()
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
        var result = await ProbeAsync(factory, Request(), Ct, baseline);
        Assert.True(result.Success);
        Assert.Equal("embedding-only-secret", key);
        Assert.Equal("embedding", result.Kind);
        Assert.DoesNotContain("embedding-only-secret", JsonSerializer.Serialize(result));
    }

    // 服务错误按类别返回，不回显原始异常或密钥。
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
    public async Task ServiceErrors_AreClassifiedWithoutExposingExceptionsOrKeys(int status, string code)
    {
        var factory = new Factory(_ => throw new HttpRequestException("private-error-secret", null,
            status == 0 ? null : (HttpStatusCode)status));
        var result = await ProbeAsync(factory, Request(), Ct);
        Assert.False(result.Success);
        Assert.Equal(code, result.Code);
        Assert.StartsWith("嵌入测试失败", result.Message);
        Assert.DoesNotContain("private-error-secret", result.Message);
    }

    // 远程 401 返回测试失败，不是本机登录失效，不回显响应正文。
    [Fact]
    public async Task Upstream401_ReportsTestFailureWithoutInvalidatingLoginOrExposingBody()
    {
        var factory = new Factory(_ => new(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("upstream-private-secret")
        });
        var result = await ProbeAsync(factory, Request(), Ct);
        Assert.Equal("authentication_failed", result.Code);
        Assert.DoesNotContain("upstream-private-secret", result.Message);
    }

    // 超时有独立原因，不会与维度错误混淆。
    [Fact]
    public async Task Timeout_ReportsDistinctReasonFromDimensionMismatch()
    {
        var factory = new Factory(_ => throw new TaskCanceledException("private-timeout"));
        var result = await ProbeAsync(factory, Request(), Ct);
        Assert.Equal("timeout", result.Code);
        Assert.Contains("20 秒", result.Message);
        Assert.DoesNotContain("维度", result.Message);
    }

    // 向量维度不符给出 1024 维原因。
    [Fact]
    public async Task DimensionMismatch_ReportsExpected1024Dimensions()
    {
        var result = await ProbeAsync(new Factory(_ => GoodEmbedding(768)), Request(), Ct);
        Assert.False(result.Success);
        Assert.Equal("dimension_mismatch", result.Code);
        Assert.Contains("1024", result.Message);
        Assert.DoesNotContain("对话", result.Message);
    }

    // 非法响应返回分类错误，不返回原始内容。
    [Theory]
    [InlineData("null")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"data\":[]}")]
    [InlineData("not-json")]
    public async Task MalformedResponse_ReturnsClassifiedErrorWithoutRawContent(string payload)
    {
        var factory = new Factory(_ => new(HttpStatusCode.OK) { Content = new StringContent(payload) });
        var result = await ProbeAsync(factory, Request(), Ct);
        Assert.False(result.Success);
        Assert.Equal("invalid_response", result.Code);
    }

    // 表单维度校验失败属于嵌入配置错误，没有网络请求。
    [Fact]
    public async Task InvalidFormDimensions_ReportConfigurationErrorWithoutNetworkCall()
    {
        var factory = new Factory(_ => throw new InvalidOperationException("不应调用"));
        var result = await ProbeAsync(factory, Request(dims: 768), Ct);
        Assert.Equal("invalid_configuration", result.Code);
        Assert.StartsWith("嵌入测试失败", result.Message);
        Assert.Equal(0, factory.Calls);
    }

    // 测试被客户端取消时继续传播取消。
    [Fact]
    public async Task ClientCancellation_PropagatesToCaller()
    {
        var factory = new Factory(_ => GoodEmbedding());
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProbeAsync(factory, Request(), cancelled.Token));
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
