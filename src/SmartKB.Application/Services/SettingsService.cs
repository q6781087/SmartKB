using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Application.Services;

/// <summary>问答和入库共用的生效配置读取器。管理端读写由 Features.Settings 处理。</summary>
public sealed class SettingsService(
    ISettingsStore settings,
    IConfiguration configuration,
    SettingsCache cache,
    LlmOptions baseline) : IRagSettingsProvider, ILlmSettingsProvider
{
    private static readonly HashSet<string> KnownKeys =
        RagDefaults.Descriptors.Select(d => d.Key)
            .Concat(LlmDefaults.Descriptors.Select(d => d.Key))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>部署时的模型配置作为默认基线</summary>
    internal LlmRuntimeSettings BuildLlmDefaults() => LlmDefaults.FromOptions(baseline);

    /// <summary>appsettings 的 RAG 节作为客户环境的默认基线</summary>
    internal RagSettings BuildDefaults()
    {
        string? S(string k, string? d) => configuration[$"RAG:{k}"] is { Length: > 0 } s ? s : d;
        int I(string k, int d) => int.TryParse(configuration[$"RAG:{k}"], out var v) ? v : d;
        bool B(string k, bool d) => bool.TryParse(configuration[$"RAG:{k}"], out var v) ? v : d;
        float? F(string k, float? d) => float.TryParse(configuration[$"RAG:{k}"],
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
        int? NI(string k, int? d) => int.TryParse(configuration[$"RAG:{k}"], out var v) ? v : d;

        return RagDefaults.Instance with
        {
            SystemPrompt = S("SystemPrompt", RagDefaults.SystemPrompt)!,
            TopK = I("TopK", RagDefaults.Instance.TopK),
            CandidateTopK = I("CandidateTopK", RagDefaults.Instance.CandidateTopK),
            HybridEnabled = B("HybridEnabled", RagDefaults.Instance.HybridEnabled),
            MetadataFilterEnabled = B("MetadataFilterEnabled", RagDefaults.Instance.MetadataFilterEnabled),
            RerankEnabled = B("RerankEnabled", RagDefaults.Instance.RerankEnabled),
            RerankProvider = S("RerankProvider", RagDefaults.Instance.RerankProvider)!,
            RerankTopN = I("RerankTopN", RagDefaults.Instance.RerankTopN),
            RrfK = I("RrfK", RagDefaults.Instance.RrfK),
            HistoryMessages = Math.Clamp(I("HistoryMessages", RagDefaults.Instance.HistoryMessages),
                RagDefaults.HistoryMessagesMin, RagDefaults.HistoryMessagesMax),
            ToolLoopMaxIterations = Math.Clamp(I("ToolLoopMaxIterations", RagDefaults.Instance.ToolLoopMaxIterations),
                RagDefaults.ToolLoopMaxIterationsMin, RagDefaults.ToolLoopMaxIterationsMax),
            QueryRewriteEnabled = B("QueryRewriteEnabled", RagDefaults.Instance.QueryRewriteEnabled),
            Temperature = F("Temperature", RagDefaults.Instance.Temperature),
            MaxOutputTokens = NI("MaxOutputTokens", RagDefaults.Instance.MaxOutputTokens)
        };
    }

    public Task<RagSettings> GetAsync(CancellationToken ct = default) =>
        cache.Get() is { } cached ? Task.FromResult(cached) : LoadAsync(ct);

    // 嵌入激活必须与数据库向量同步，不使用各实例的 TTL 缓存。
    public Task<LlmRuntimeSettings> GetLlmAsync(CancellationToken ct = default) => LoadLlmAsync(ct);

    Task<LlmRuntimeSettings> ILlmSettingsProvider.GetAsync(CancellationToken ct) => GetLlmAsync(ct);

    private async Task<LlmRuntimeSettings> LoadLlmAsync(CancellationToken ct)
    {
        var overrides = await ReadOverridesAsync(ct);
        var settingsValue = LlmDefaults.Apply(BuildLlmDefaults(), overrides);
        return cache.SetLlm(settingsValue);
    }

    private async Task<RagSettings> LoadAsync(CancellationToken ct)
    {
        var version = cache.Version;
        var overrides = await ReadOverridesAsync(ct);
        var settingsValue = Apply(BuildDefaults(), overrides);
        return cache.Set(settingsValue, version);
    }

    private async Task<Dictionary<string, JsonElement>> ReadOverridesAsync(CancellationToken ct) =>
        ToOverrides(await settings.ListRuntimeSettingsAsync(ct));

    /// <summary>把 sys_settings 覆盖项应用到默认配置（纯函数，可单测）</summary>
    public static RagSettings Apply(RagSettings defaults, IReadOnlyDictionary<string, JsonElement> overrides)
    {
        var s = defaults;
        JsonElement? O(string key) => overrides.TryGetValue(key, out var v) ? v : null;

        string? Str(string key) => O(key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
        int? Int(string key) => O(key) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;
        bool? Bool(string key) => O(key) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : null;
        double? Num(string key) => O(key) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var n) ? n : null;

        return s with
        {
            SystemPrompt = Str("rag.system_prompt") is { Length: > 0 } prompt ? prompt : s.SystemPrompt,
            TopK = Math.Clamp(Int("rag.top_k") ?? s.TopK, 1, 30),
            CandidateTopK = Math.Clamp(Int("rag.candidate_top_k") ?? s.CandidateTopK, 1, 100),
            HybridEnabled = Bool("rag.hybrid_enabled") ?? s.HybridEnabled,
            MetadataFilterEnabled = Bool("rag.metadata_filter_enabled") ?? s.MetadataFilterEnabled,
            RerankEnabled = Bool("rag.rerank_enabled") ?? s.RerankEnabled,
            RerankProvider = Str("rag.rerank_provider") is { Length: > 0 } p ? p : s.RerankProvider,
            RerankTopN = Math.Clamp(Int("rag.rerank_top_n") ?? s.RerankTopN, 1, 50),
            Temperature = Num("rag.temperature") is { } t ? (float)Math.Clamp(t, 0, 2) : s.Temperature,
            MaxOutputTokens = Int("rag.max_output_tokens") is { } m ? Math.Clamp(m, 128, 32768) : s.MaxOutputTokens,
            HistoryMessages = Math.Clamp(Int("rag.history_messages") ?? s.HistoryMessages,
                RagDefaults.HistoryMessagesMin, RagDefaults.HistoryMessagesMax),
            ToolLoopMaxIterations = Math.Clamp(Int("rag.tool_loop_max_iterations") ?? s.ToolLoopMaxIterations,
                RagDefaults.ToolLoopMaxIterationsMin, RagDefaults.ToolLoopMaxIterationsMax),
            QueryRewriteEnabled = Bool("rag.query_rewrite_enabled") ?? s.QueryRewriteEnabled
        };
    }

    /// <summary>把 sys_settings 行投影成覆盖字典（坏 JSON 与未知 key 忽略）</summary>
    internal static Dictionary<string, JsonElement> ToOverrides(IEnumerable<SysSetting> rows)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!KnownKeys.Contains(row.Key)) continue;
            try
            {
                using var doc = JsonDocument.Parse(row.ValueJson);
                result[row.Key] = doc.RootElement.Clone();
            }
            catch (JsonException) { /* 坏配置忽略，回退默认 */ }
        }
        return result;
    }

    /// <summary>默认值的 JSON 表示（前端表单用）</summary>
    public static JsonElement DefaultValue(string key, RagSettings s, LlmRuntimeSettings? llm = null)
    {
        object? value = key switch
        {
            "rag.system_prompt" => s.SystemPrompt,
            "rag.top_k" => s.TopK,
            "rag.candidate_top_k" => s.CandidateTopK,
            "rag.hybrid_enabled" => s.HybridEnabled,
            "rag.metadata_filter_enabled" => s.MetadataFilterEnabled,
            "rag.rerank_enabled" => s.RerankEnabled,
            "rag.rerank_provider" => s.RerankProvider,
            "rag.rerank_top_n" => s.RerankTopN,
            "rag.temperature" => s.Temperature,
            "rag.max_output_tokens" => s.MaxOutputTokens,
            "rag.history_messages" => s.HistoryMessages,
            "rag.tool_loop_max_iterations" => s.ToolLoopMaxIterations,
            "rag.query_rewrite_enabled" => s.QueryRewriteEnabled,
            "llm.chat.mode" => llm?.ChatMode,
            "llm.chat.base_url" => llm?.ChatBaseUrl,
            "llm.chat.model" => llm?.ChatModel,
            "llm.embedding.mode" => llm?.EmbeddingMode,
            "llm.embedding.base_url" => llm?.EmbeddingBaseUrl,
            "llm.embedding.model" => llm?.EmbeddingModel,
            "llm.embedding.dims" => 1024,
            _ => null
        };
        return JsonSerializer.SerializeToElement(value);
    }
}
