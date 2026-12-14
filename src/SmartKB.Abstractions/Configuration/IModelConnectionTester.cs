namespace SmartKB.Abstractions.Configuration;

/// <summary>仅用本次配置探测指定模型，不切换运行时客户端，不返回上游正文。</summary>
public interface IModelConnectionTester
{
    Task<ModelProbeOutcome> TestAsync(string kind, LlmOptions options, CancellationToken ct);
}

public enum ModelProbeOutcome { Success, EmptyChat, InvalidEmbedding, DimensionMismatch }
