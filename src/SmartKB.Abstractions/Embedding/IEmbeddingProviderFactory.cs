using SmartKB.Abstractions.Configuration;

namespace SmartKB.Abstractions.Embedding;

/// <summary>
/// 按给定配置创建一次性向量化 Provider。
/// 用于重建向量：需要按「待应用的配置快照」向量化存量分块，而不能复用当前激活的单例。
/// </summary>
public interface IEmbeddingProviderFactory
{
    IEmbeddingProvider Create(LlmOptions options);
}
