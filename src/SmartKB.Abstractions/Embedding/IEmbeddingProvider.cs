namespace SmartKB.Abstractions.Embedding;

/// <summary>Embedding 服务抽象：Local / Online 共用同一套 OpenAI 兼容实现。</summary>
public interface IEmbeddingProvider
{
    /// <summary>固定一次文档处理的配置；测试替身和静态提供者可直接复用自身。</summary>
    Task<IEmbeddingProvider> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(this);

    /// <summary>单批向量化（调用方控制批量大小，建议 ≤32）</summary>
    Task<float[][]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}
