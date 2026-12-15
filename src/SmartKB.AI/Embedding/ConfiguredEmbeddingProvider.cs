using Microsoft.Extensions.DependencyInjection;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Embedding;

namespace SmartKB.AI.Embedding;

/// <summary>按当前已激活的数据库配置解析；整个批处理使用固定快照。</summary>
public sealed class ConfiguredEmbeddingProvider(
    IServiceScopeFactory scopes, IHttpClientFactory clients, LlmOptions baseline) : IEmbeddingProvider
{
    public async Task<IEmbeddingProvider> SnapshotAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var settings = await scope.ServiceProvider.GetRequiredService<ILlmSettingsProvider>().GetAsync(ct);
        return new OpenAiEmbeddingProvider(clients, LlmDefaults.Merge(baseline, settings));
    }

    public async Task<float[][]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
        await (await SnapshotAsync(ct)).EmbedBatchAsync(texts, ct);
}
