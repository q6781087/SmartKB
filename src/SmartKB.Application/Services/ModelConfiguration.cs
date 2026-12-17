using System.Text.Json;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Application.Services;

/// <summary>只包含可持久化的非密钥模型字段，绝不序列化 LlmOptions。</summary>
public static class ModelConfiguration
{
    internal const string ImportMarker = "system.model-configuration-migrated-v1";

    public static Task<bool> IsInitializedAsync(ISettingsStore settings, CancellationToken ct = default) =>
        settings.AnyAsync(ImportMarker, ct);

    public static Dictionary<string, JsonElement> Values(LlmRuntimeSettings s) => new()
    {
        ["llm.chat.mode"] = JsonSerializer.SerializeToElement(s.ChatMode),
        ["llm.chat.base_url"] = JsonSerializer.SerializeToElement(s.ChatBaseUrl),
        ["llm.chat.model"] = JsonSerializer.SerializeToElement(s.ChatModel),
        ["llm.embedding.mode"] = JsonSerializer.SerializeToElement(s.EmbeddingMode),
        ["llm.embedding.base_url"] = JsonSerializer.SerializeToElement(s.EmbeddingBaseUrl),
        ["llm.embedding.model"] = JsonSerializer.SerializeToElement(s.EmbeddingModel),
        ["llm.embedding.dims"] = JsonSerializer.SerializeToElement(1024)
    };

    public static Dictionary<string, JsonElement> EmbeddingValues(LlmRuntimeSettings s) =>
        Values(s).Where(kv => kv.Key.StartsWith("llm.embedding.")).ToDictionary();

    public static bool SameEmbedding(LlmRuntimeSettings a, LlmRuntimeSettings b) =>
        string.Equals(a.EmbeddingMode, b.EmbeddingMode, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(OpenAiEndpoint.Normalize(a.EmbeddingBaseUrl), OpenAiEndpoint.Normalize(b.EmbeddingBaseUrl), StringComparison.Ordinal) &&
        a.EmbeddingModel == b.EmbeddingModel && a.EmbeddingDims == b.EmbeddingDims;

    public static Dictionary<string, JsonElement> ReadPending(EmbeddingRebuildJob job) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.ConfigurationJson)!;

    /// <summary>把配置值写入 sys_settings（不提交，由调用方统一 SaveChanges）</summary>
    public static async Task WriteAsync(
        ISettingsStore settings, Dictionary<string, JsonElement> values, CancellationToken ct)
    {
        foreach (var (key, value) in values)
        {
            var row = await settings.GetOrCreateAsync(key, ct);
            row.ValueJson = value.GetRawText();
            row.UpdatedAt = DateTime.UtcNow;
            row.Description = LlmDefaults.Descriptors.FirstOrDefault(d => d.Key == key)?.Label ?? row.Description;
        }
    }
}
