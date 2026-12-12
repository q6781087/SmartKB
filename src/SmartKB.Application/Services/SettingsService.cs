using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Embedding;
using SmartKB.Application.Dtos;
using SmartKB.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Application.Services;

/// <summary>
/// 运行时配置中心：默认值来自 appsettings（RAG 节 + Llm 节），管理后台写入 sys_settings 覆盖。
/// 只放"问答行为"参数与模型端点/模型名——连接串、ApiKey 一律不走这里（仅环境变量注入）。
/// </summary>
public interface ISettingsService : IRagSettingsProvider, ILlmSettingsProvider
{
    /// <summary>后台列表：配置项元数据 + 当前生效值 + 来源</summary>
    Task<SettingsResponse> GetAllAsync(CancellationToken ct = default);

    /// <summary>批量更新（key 必须在白名单内，值按类型与范围校验）</summary>
    Task<RagSettings> UpdateAsync(Dictionary<string, JsonElement> updates, CancellationToken ct = default);

    /// <summary>恢复默认：删除所有 rag.* 与 llm.* 覆盖记录</summary>
    Task<RagSettings> ResetAsync(CancellationToken ct = default);
}

public class SettingsService(
    SmartKbDbContext db,
    IConfiguration configuration,
    SettingsCache cache,
    LlmOptions? llmOptions = null) : ISettingsService
{
    private const string KeyPrefix = "rag.";
    private const string LlmKeyPrefix = "llm.";

    private readonly LlmOptions _llmOptions = llmOptions ?? new LlmOptions();

    private static readonly HashSet<string> KnownKeys =
        RagDefaults.Descriptors.Select(d => d.Key)
            .Concat(LlmDefaults.Descriptors.Select(d => d.Key))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>部署时的模型配置作为默认基线</summary>
    private LlmRuntimeSettings BuildLlmDefaults() => LlmDefaults.FromOptions(_llmOptions);

    /// <summary>appsettings 的 RAG 节作为客户环境的默认基线</summary>
    private RagSettings BuildDefaults()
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
            QueryRewriteEnabled = B("QueryRewriteEnabled", RagDefaults.Instance.QueryRewriteEnabled),
            Temperature = F("Temperature", RagDefaults.Instance.Temperature),
            MaxOutputTokens = NI("MaxOutputTokens", RagDefaults.Instance.MaxOutputTokens)
        };
    }

    public Task<RagSettings> GetAsync(CancellationToken ct = default) =>
        cache.Get() is { } cached ? Task.FromResult(cached) : LoadAsync(ct);

    // 嵌入激活必须与数据库向量同步，不使用各实例的 TTL 缓存。
    public Task<LlmRuntimeSettings> GetLlmAsync(CancellationToken ct = default) => LoadLlmAsync(ct);

    // ISettingsService 同时实现 IRagSettingsProvider（RagSettings）与 ILlmSettingsProvider（LlmRuntimeSettings），
    // 两个 GetAsync 返回类型不同，LLM 侧用显式接口实现转发到 GetLlmAsync
    Task<LlmRuntimeSettings> ILlmSettingsProvider.GetAsync(CancellationToken ct) => GetLlmAsync(ct);

    private async Task<LlmRuntimeSettings> LoadLlmAsync(CancellationToken ct)
    {
        var overrides = await ReadOverridesAsync(ct);
        var settings = LlmDefaults.Apply(BuildLlmDefaults(), overrides);
        return cache.SetLlm(settings);
    }

    private async Task<RagSettings> LoadAsync(CancellationToken ct)
    {
        var overrides = await ReadOverridesAsync(ct);
        var settings = Apply(BuildDefaults(), overrides);
        return cache.Set(settings);
    }

    private async Task<Dictionary<string, JsonElement>> ReadOverridesAsync(CancellationToken ct)
    {
        var rows = await db.Settings.AsNoTracking()
            .Where(s => s.Key.StartsWith(KeyPrefix) || s.Key.StartsWith(LlmKeyPrefix))
            .ToListAsync(ct);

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
            QueryRewriteEnabled = Bool("rag.query_rewrite_enabled") ?? s.QueryRewriteEnabled
        };
    }

    public async Task<SettingsResponse> GetAllAsync(CancellationToken ct = default)
    {
        var job = await ModelConfiguration.LatestAsync(db, ct);
        var pending = job is { Status: "pending" or "queued" or "running" or "failed" }
            ? ModelConfiguration.ReadPending(job) : new Dictionary<string, JsonElement>();
        var overrides = await ReadOverridesAsync(ct);
        var defaults = BuildDefaults();
        var effective = Apply(defaults, overrides);
        var llmDefaults = BuildLlmDefaults();
        var llmEffective = LlmDefaults.Apply(llmDefaults, overrides);

        var rows = await db.Settings.AsNoTracking()
            .Where(s => s.Key.StartsWith(KeyPrefix) || s.Key.StartsWith(LlmKeyPrefix))
            .ToDictionaryAsync(s => s.Key, ct);

        var items = RagDefaults.Descriptors.Concat(LlmDefaults.Descriptors).Select(d =>
        {
            var hasOverride = overrides.TryGetValue(d.Key, out var value);
            if (!hasOverride)
                value = DefaultValue(d.Key, defaults, llmEffective);
            var isPending = pending.TryGetValue(d.Key, out var pendingValue);
            if (isPending) value = pendingValue;
            return new SettingItemDto(
                d.Key, d.Label, d.Group, d.Type, d.Description,
                value, isPending ? "pending" : hasOverride ? "database" : "default",
                hasOverride && rows.TryGetValue(d.Key, out var row) ? row.UpdatedAt : null);
        }).ToList();

        return new SettingsResponse(items, effective, llmEffective,
            job is null ? null : new EmbeddingRebuildDto(job.Id, job.Status, job.Completed, job.Total, job.Error),
            !string.IsNullOrWhiteSpace(_llmOptions.Chat.ApiKey), !string.IsNullOrWhiteSpace(_llmOptions.Embedding.ApiKey));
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

    public async Task<RagSettings> UpdateAsync(
        Dictionary<string, JsonElement> updates, CancellationToken ct = default)
    {
        await using var modelLock = await EmbeddingModelLock.AcquireAsync(db, exclusive: true, ct);
        if (updates.Count == 0)
            throw new BusinessRuleException("没有需要更新的配置项");

        foreach (var (key, value) in updates)
        {
            var descriptor = AllDescriptors.FirstOrDefault(d =>
                string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));
            if (descriptor is null)
                throw new BusinessRuleException($"未知配置项：{key}");
            ValidateValue(descriptor, value);
        }

        updates = updates.ToDictionary(kv => AllDescriptors.First(d =>
            string.Equals(d.Key, kv.Key, StringComparison.OrdinalIgnoreCase)).Key, kv => kv.Value);
        var staged = await StageEmbeddingAsync(updates, ct);

        foreach (var (key, value) in updates)
        {
            if (staged && key.StartsWith("llm.embedding.")) continue;
            var canonicalKey = AllDescriptors
                .First(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase)).Key;
            var descriptor = AllDescriptors.First(d => d.Key == canonicalKey);
            var json = JsonSerializer.Serialize(value);

            var existing = await db.Settings.FindAsync(new object?[] { canonicalKey }, ct);
            if (existing is null)
            {
                db.Settings.Add(new SysSetting
                {
                    Key = canonicalKey,
                    ValueJson = json,
                    Description = descriptor.Label,
                    UpdatedAt = DateTime.UtcNow
                });
            }
            else
            {
                existing.ValueJson = json;
                existing.UpdatedAt = DateTime.UtcNow;
            }
        }

        await db.SaveChangesAsync(ct);
        Invalidate();
        return await LoadAsync(ct);
    }

    public async Task<RagSettings> ResetAsync(CancellationToken ct = default)
    {
        await using var modelLock = await EmbeddingModelLock.AcquireAsync(db, exclusive: true, ct);
        var staged = await StageEmbeddingAsync(ModelConfiguration.EmbeddingValues(BuildLlmDefaults()), ct);
        var rows = await db.Settings
            .Where(s => s.Key.StartsWith(KeyPrefix) || s.Key.StartsWith(LlmKeyPrefix))
            .ToListAsync(ct);
        if (staged) rows = rows.Where(s => !s.Key.StartsWith("llm.embedding.")).ToList();
        if (rows.Count > 0)
        {
            db.Settings.RemoveRange(rows);
        }
        await db.SaveChangesAsync(ct);
        Invalidate();
        return await GetAsync(ct);
    }

    private void Invalidate() => cache.Invalidate();

    private async Task<bool> StageEmbeddingAsync(Dictionary<string, JsonElement> updates, CancellationToken ct)
    {
        if (!updates.Keys.Any(k => k.StartsWith("llm.embedding."))) return false;
        var current = await GetLlmAsync(ct);
        var latest = await ModelConfiguration.LatestAsync(db, ct);
        if (latest is { Status: "queued" or "running" })
            throw new BusinessRuleException("嵌入模型正在重建，请等待任务完成后再修改或恢复默认值");
        var basis = latest is { Status: "pending" or "failed" }
            ? LlmDefaults.Apply(current, ModelConfiguration.ReadPending(latest)) : current;
        var proposed = LlmDefaults.Apply(basis, updates);
        if (latest is { Status: "pending" or "failed" })
        {
            latest.Status = "cancelled";
            latest.Error = null;
            latest.UpdatedAt = DateTime.UtcNow;
        }
        if (ModelConfiguration.SameEmbedding(current, proposed)) return false;
        if (!await db.Chunks.AnyAsync(ct))
        {
            foreach (var (key, value) in ModelConfiguration.EmbeddingValues(proposed)) updates[key] = value;
            return false;
        }
        db.EmbeddingRebuildJobs.Add(new EmbeddingRebuildJob
        {
            ConfigurationJson = JsonSerializer.Serialize(ModelConfiguration.EmbeddingValues(proposed)),
            Total = await db.Chunks.CountAsync(ct)
        });
        return true;
    }

    public static void ValidateModelValue(string key, JsonElement value) =>
        ValidateValue(AllDescriptors.First(d => d.Key == key), value);

    /// <summary>全部可编辑配置项（RAG 行为 + 模型配置）</summary>
    private static IReadOnlyList<RagSettingDescriptor> AllDescriptors { get; } =
        RagDefaults.Descriptors.Concat(LlmDefaults.Descriptors).ToList();

    private static void ValidateValue(RagSettingDescriptor d, JsonElement v)
    {
        // 数值项允许显式传 null = 清除该覆盖、恢复默认（前端"留空"）
        var isNull = v.ValueKind == JsonValueKind.Null;
        var ok = isNull
            ? d.Type is "int" or "number"
            : d.Type switch
            {
                "string" => v.ValueKind == JsonValueKind.String,
                "enum" => v.ValueKind == JsonValueKind.String,
                "bool" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "int" => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out _),
                "number" => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out _),
                _ => false
            };
        if (!ok)
            throw new BusinessRuleException($"配置项 {d.Label} 的值类型不正确（要求 {d.Type}）");
        if (isNull && d.Key == "llm.embedding.dims")
            throw new BusinessRuleException("向量维度固定为 1024");
        if (isNull) return;

        if (d.Key.StartsWith("llm."))
        {
            if (d.Key.EndsWith(".mode") && !LlmModes.IsValid(v.GetString()))
                throw new BusinessRuleException("模型模式仅支持 Local / Online");
            if (d.Key.EndsWith(".base_url") &&
                (!Uri.TryCreate(v.GetString(), UriKind.Absolute, out var uri) ||
                 uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
                 !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || v.GetString()!.Length > 500))
                throw new BusinessRuleException("模型端点必须是有效的 HTTP(S) 地址，不能包含账号、密码、查询参数或片段");
            if (d.Key.EndsWith(".model") && (string.IsNullOrWhiteSpace(v.GetString()) || v.GetString()!.Length > 200))
                throw new BusinessRuleException("模型名称长度须在 1–200 字符之间");
            if (d.Key.EndsWith(".dims") && v.GetInt32() != 1024)
                throw new BusinessRuleException("向量维度固定为 1024");
        }

        switch (d.Key)
        {
            case "rag.system_prompt" when v.GetString() is { Length: > 8000 } or { Length: 0 }:
                throw new BusinessRuleException("系统提示词长度须在 1–8000 字符之间");
            case "rag.rerank_provider" when v.GetString() is not ("Heuristic" or "Api"):
                throw new BusinessRuleException("重排实现仅支持 Heuristic 或 Api");
            case "rag.top_k" when v.GetInt32() is < 1 or > 30:
                throw new BusinessRuleException("top_k 须在 1–30 之间");
            case "rag.candidate_top_k" when v.GetInt32() is < 1 or > 100:
                throw new BusinessRuleException("candidate_top_k 须在 1–100 之间");
            case "rag.rerank_top_n" when v.GetInt32() is < 1 or > 50:
                throw new BusinessRuleException("rerank_top_n 须在 1–50 之间");
            case "rag.temperature" when v.GetDouble() is < 0 or > 2:
                throw new BusinessRuleException("temperature 须在 0–2 之间");
            case "rag.max_output_tokens" when v.GetInt32() is < 128 or > 32768:
                throw new BusinessRuleException("max_output_tokens 须在 128–32768 之间");
            case "rag.history_messages" when v.GetInt32() is < RagDefaults.HistoryMessagesMin or > RagDefaults.HistoryMessagesMax:
                throw new BusinessRuleException($"历史消息条数须在 {RagDefaults.HistoryMessagesMin}–{RagDefaults.HistoryMessagesMax} 之间");
        }
    }
}
