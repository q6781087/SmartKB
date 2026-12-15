using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Embedding;

namespace SmartKB.AI.Embedding;

/// <summary>按传入的配置快照构造一次性 Provider，供向量重建使用。</summary>
public sealed class EmbeddingProviderFactory(IHttpClientFactory factory) : IEmbeddingProviderFactory
{
    public IEmbeddingProvider Create(LlmOptions options) => new OpenAiEmbeddingProvider(factory, options);
}
