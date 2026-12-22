using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Embedding;

namespace SmartKB.Tests.Models;

/// <summary>
/// 统一 OpenAI 兼容 Embedding：Local / Online 共用 /embeddings 请求格式，
/// 仅 ApiKey 策略不同；乱序返回按 index 归位；BaseUrl 自动补 /v1。
/// </summary>
public class FoundryEmbeddingTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _response;
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        public RecordingHandler(string response) => _response = response;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_response, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class FakeFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static LlmOptions Options(string mode = LlmModes.Local, string apiKey = "") => new()
    {
        Chat = new ChatLlmOptions { Mode = LlmModes.Online, ApiKey = "chat-key" },
        Embedding = new EmbeddingLlmOptions
        {
            Mode = mode,
            BaseUrl = "http://127.0.0.1:5273/v1",
            EmbeddingModel = "qwen3-embedding-0.6b-generic-gpu:1",
            EmbeddingDims = 1024,
            ApiKey = apiKey
        }
    };

    private static readonly string ValidResponse = JsonSerializer.Serialize(new
    {
        data = new[] { new { index = 1, embedding = Enumerable.Repeat(0.4f, 1024).ToArray() },
                       new { index = 0, embedding = Enumerable.Repeat(0.1f, 1024).ToArray() } }
    });
    private static readonly string SingleResponse = JsonSerializer.Serialize(new
    {
        data = new[] { new { index = 0, embedding = Enumerable.Repeat(0.1f, 1024).ToArray() } }
    });

    // 本地模式调用 embeddings 端点，按 index 还原顺序，无需配置 API Key。
    [Fact]
    public async Task LocalEmbeddings_RestoreIndexOrderWithoutRequiringApiKey()
    {
        var handler = new RecordingHandler(ValidResponse);
        var provider = new OpenAiEmbeddingProvider(
            new FakeFactory(new HttpClient(handler)), Options());

        var vectors = await provider.EmbedBatchAsync(["第一句", "第二句"], TestContext.Current.CancellationToken);

        Assert.Equal(2, vectors.Length);
        Assert.Equal(0.1f, vectors[0][0]); // index=0 排到首位，尽管响应里在后
        Assert.Equal(0.4f, vectors[1][0]);
        Assert.Equal("/v1/embeddings", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Null(handler.LastRequest.Headers.Authorization); // 本地无密钥时不带 Bearer
        Assert.Contains("qwen3-embedding-0.6b-generic-gpu:1", handler.LastBody!);
        Assert.Contains("\"dimensions\":1024", handler.LastBody!);
    }

    // 本地模式，配置了 ApiKey 时作为 Bearer 发出。
    [Fact]
    public async Task LocalEmbeddings_SendConfiguredApiKeyAsBearer()
    {
        var handler = new RecordingHandler(SingleResponse);
        var provider = new OpenAiEmbeddingProvider(
            new FakeFactory(new HttpClient(handler)), Options(apiKey: "local-placeholder"));

        await provider.EmbedBatchAsync(["测试"], TestContext.Current.CancellationToken);

        Assert.Equal("Bearer", handler.LastRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("local-placeholder", handler.LastRequest.Headers.Authorization.Parameter);
    }

    // 在线模式，必须带 ApiKey，且发出 Bearer。
    [Fact]
    public async Task OnlineEmbeddings_RequireApiKeyAndSendBearer()
    {
        var missing = new OpenAiEmbeddingProvider(
            new FakeFactory(new HttpClient(new RecordingHandler(ValidResponse))),
            Options(mode: LlmModes.Online));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            missing.EmbedBatchAsync(["a"], TestContext.Current.CancellationToken));

        var handler = new RecordingHandler(SingleResponse);
        var provider = new OpenAiEmbeddingProvider(
            new FakeFactory(new HttpClient(handler)),
            Options(mode: LlmModes.Online, apiKey: "sk-cloud"));
        await provider.EmbedBatchAsync(["a"], TestContext.Current.CancellationToken);

        Assert.Equal("Bearer", handler.LastRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("sk-cloud", handler.LastRequest.Headers.Authorization.Parameter);
    }

    // 裸地址自动补 v1，兼容 Ollama 默认端口。
    [Fact]
    public async Task BareEndpoint_AppendsV1ForDefaultOllamaPort()
    {
        var handler = new RecordingHandler(SingleResponse);
        var options = Options();
        options.Embedding.BaseUrl = "http://localhost:11434";
        options.Embedding.EmbeddingModel = "bge-m3";
        var provider = new OpenAiEmbeddingProvider(new FakeFactory(new HttpClient(handler)), options);

        await provider.EmbedBatchAsync(["a"], TestContext.Current.CancellationToken);

        Assert.Equal("/v1/embeddings", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Contains("bge-m3", handler.LastBody!);
    }

    // 返回数量不符时抛错。
    [Fact]
    public async Task EmbeddingResponse_RejectsUnexpectedResultCount()
    {
        var handler = new RecordingHandler("""{"data":[{"index":0,"embedding":[0.1]}]}""");
        var provider = new OpenAiEmbeddingProvider(
            new FakeFactory(new HttpClient(handler)), Options());

        await Assert.ThrowsAsync<EmbeddingResponseException>(() =>
            provider.EmbedBatchAsync(["a", "b"], TestContext.Current.CancellationToken));
    }
}
