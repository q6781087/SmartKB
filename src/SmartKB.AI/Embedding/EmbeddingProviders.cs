using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartKB.Abstractions.Configuration;

namespace SmartKB.AI.Embedding;

/// <summary>可分类的向量响应错误，不携带第三方响应正文或凭据。</summary>
public sealed class EmbeddingResponseException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>Embedding 服务抽象：Local / Online 共用同一套 OpenAI 兼容实现</summary>
public interface IEmbeddingProvider
{
    /// <summary>固定一次文档处理的配置；测试替身和静态提供者可直接复用自身。</summary>
    Task<IEmbeddingProvider> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(this);
    /// <summary>单批向量化（调用方控制批量大小，建议 ≤32）</summary>
    Task<float[][]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}

/// <summary>
/// 统一的 OpenAI 兼容 /embeddings 实现。
/// Mode=Online：ApiKey 必配并发 Bearer 头；Mode=Local：可省略密钥（写了则照发，兼容带鉴权的本地网关）。
/// Ollama /v1/embeddings、Foundry Local /v1/embeddings 与智谱 /v4/embeddings 请求格式一致，
/// 均支持 model / input / dimensions，故无需为每家维护单独实现。
/// </summary>
public class OpenAiEmbeddingProvider(IHttpClientFactory factory, LlmOptions options) : IEmbeddingProvider
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<float[][]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var o = options.Embedding;
        if (o.EmbeddingDims != 1024)
            throw new InvalidOperationException("向量维度固定为 1024");
        var online = !LlmModes.IsLocal(o.Mode);

        if (online && string.IsNullOrWhiteSpace(o.ApiKey))
            throw new InvalidOperationException(
                "Llm:Embedding:ApiKey 未配置（应通过环境变量 Llm__Embedding__ApiKey 注入）");

        using var client = factory.CreateClient("llm-embedding");
        client.BaseAddress = new Uri(OpenAiEndpoint.Normalize(o.BaseUrl));
        client.DefaultRequestHeaders.Authorization = string.IsNullOrWhiteSpace(o.ApiKey)
            ? null
            : new AuthenticationHeaderValue("Bearer", o.ApiKey.Trim());

        var body = new
        {
            model = o.EmbeddingModel,
            input = texts,
            dimensions = o.EmbeddingDims
        };

        // 429/5xx 指数退避（在线服务低并发档位容易触发限流）
        for (var attempt = 1; ; attempt++)
        {
            using var resp = await client.PostAsJsonAsync("embeddings", body, JsonOpts, ct);

            if (!resp.IsSuccessStatusCode && ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500))
            {
                if (attempt >= 4)
                    resp.EnsureSuccessStatusCode(); // 重试耗尽，抛出原始错误
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct); // 2s/4s/8s
                continue;
            }
            resp.EnsureSuccessStatusCode();

            var payload = await resp.Content.ReadFromJsonAsync<OpenAiEmbeddingResponse>(JsonOpts, ct);
            if (payload?.Data is null || payload.Data.Any(d => d is null || d.Embedding is null))
                throw new EmbeddingResponseException("invalid_response", "Embedding 响应为空或缺少向量数据");

            // 按 index 归位，保证与输入顺序一致（本地与在线服务的返回顺序都不保证稳定）
            var data = payload.Data.OrderBy(d => d.Index).ToArray();
            if (data.Length != texts.Count)
                throw new EmbeddingResponseException("invalid_response", $"Embedding 返回数量不符：期望 {texts.Count}，实际 {data.Length}");
            if (data.Select(d => d.Index).Distinct().Count() != texts.Count ||
                data.Where((d, i) => d.Index != i).Any())
                throw new EmbeddingResponseException("invalid_response", "Embedding 返回的 index 不连续或重复");
            if (data.Any(d => d.Embedding.Length != 1024))
                throw new EmbeddingResponseException("dimension_mismatch", "Embedding 返回向量必须为 1024 维");
            if (data.Any(d => d.Embedding.Any(v => !float.IsFinite(v))))
                throw new EmbeddingResponseException("invalid_response", "Embedding 返回向量必须为有限数值");

            return data.Select(d => d.Embedding).ToArray();
        }
    }

    private sealed class OpenAiEmbeddingResponse
    {
        public List<Item> Data { get; set; } = [];

        public sealed class Item
        {
            public int Index { get; set; }
            public float[] Embedding { get; set; } = [];
        }
    }
}
