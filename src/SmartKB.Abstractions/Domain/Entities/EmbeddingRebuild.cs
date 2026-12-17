namespace SmartKB.Abstractions.Domain.Entities;

/// <summary>非密钥模型配置及其持久化重建任务。只有成功提交后才替换当前向量。</summary>
public class EmbeddingRebuildJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ConfigurationJson { get; set; } = "{}";
    public string Status { get; set; } = "pending";
    public int Completed { get; set; }
    public int Total { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>暂存新向量；不更改分块 ID、原文、引用、授权或现有检索向量。</summary>
public class EmbeddingRebuildVector
{
    public Guid JobId { get; set; }
    public long ChunkId { get; set; }
    public string ContentHash { get; set; } = "";
    /// <summary>原始浮点向量；pgvector 类型转换在 Infrastructure 的列映射里完成</summary>
    public float[]? Embedding { get; set; }
}
