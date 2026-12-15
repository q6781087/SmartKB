using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartKB.Abstractions.Configuration;

/// <summary>
/// 模型模式只有两种：Local（本地 OpenAI 兼容服务，如 Ollama / Foundry Local）
/// 与 Online（在线 OpenAI 兼容接口，如智谱 / Agnes）。
/// Chat 与 Embedding 各自持有 Mode，允许「在线聊天 + 本地嵌入」等任意组合。
/// </summary>
public static class LlmModes
{
    public const string Local = "Local";
    public const string Online = "Online";

    public static readonly string[] All = [Local, Online];

    public static bool IsValid(string? mode) =>
        mode is not null && All.Contains(mode, StringComparer.OrdinalIgnoreCase);

    public static bool IsLocal(string? mode) =>
        string.Equals(mode, Local, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? mode, string fallback) =>
        IsValid(mode) ? mode! : fallback;
}

/// <summary>
/// OpenAI 兼容端点的 BaseUrl 归一：已是版本路径（/v1、/v4 等）保持原样，
/// 裸地址（Ollama 常见写法 http://localhost:11434）补 /v1，最后统一以 / 结尾。
/// </summary>
public static class OpenAiEndpoint
{
    public static string Normalize(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        var last = new Uri(trimmed).AbsolutePath.Trim('/').Split('/').LastOrDefault() ?? "";
        var isVersion = last.Length >= 2 &&
            char.ToLowerInvariant(last[0]) == 'v' && last.Skip(1).All(char.IsDigit);
        return isVersion ? trimmed + "/" : trimmed + "/v1/";
    }
}

/// <summary>
/// LLM 部署配置（与 appsettings Llm 节对应）。
/// Chat / Embedding 两块结构对称，各自独立选择本地或在线；ApiKey 仅环境变量注入。
/// </summary>
public class LlmOptions
{
    public ChatLlmOptions Chat { get; set; } = new();
    public EmbeddingLlmOptions Embedding { get; set; } = new();
}

/// <summary>对话模型配置：Mode=Local 走本地兼容端点，Mode=Online 走在线兼容端点（需 ApiKey）。</summary>
public class ChatLlmOptions
{
    public string Mode { get; set; } = LlmModes.Online;
    public string BaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";
    public string ChatModel { get; set; } = "glm-4.7";
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>
/// 嵌入模型配置：与 Chat 完全对称的 Local / Online 二选一。
/// EmbeddingDims 必须等于向量库列维度（vector(1024)），换模型需重建索引。
/// </summary>
public class EmbeddingLlmOptions
{
    public string Mode { get; set; } = LlmModes.Local;
    public string BaseUrl { get; set; } = "http://localhost:11434/v1";
    public string EmbeddingModel { get; set; } = "bge-m3";
    public int EmbeddingDims { get; set; } = 1024;
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>
/// LLM 运行时配置（后台可改的部分）。
/// Chat 和 Embedding 的非密钥参数来自配置中心；嵌入切换经过重建后才激活。
/// ApiKey 永远只走环境变量，不进配置中心。
/// </summary>
public record LlmRuntimeSettings
{
    /// <summary>Local / Online；空字符串 = 未覆盖</summary>
    public string ChatMode { get; init; } = "";
    public string ChatBaseUrl { get; init; } = "";
    public string ChatModel { get; init; } = "";

    /// <summary>当前生效的嵌入配置，待重建值另行保存。</summary>
    public string EmbeddingMode { get; init; } = "";
    public string EmbeddingBaseUrl { get; init; } = "";
    public string EmbeddingModel { get; init; } = "";
    public int EmbeddingDims { get; init; }

    /// <summary>配置版本号（缓存失效与后台展示）</summary>
    [JsonIgnore]
    public int Version { get; init; }

    public static readonly LlmRuntimeSettings Empty = new();

    public bool IsEmpty =>
        ChatMode.Length == 0 && ChatBaseUrl.Length == 0 && ChatModel.Length == 0 && EmbeddingModel.Length == 0;
}

/// <summary>模型配置项元数据与合并逻辑（后台可编辑项、默认值、sys_settings 覆盖应用）</summary>
public static class LlmDefaults
{
    public static readonly string[] AllowedModes = LlmModes.All;

    /// <summary>后台可编辑的非密钥参数。</summary>
    public static readonly IReadOnlyList<RagSettingDescriptor> Descriptors =
    [
        new("llm.chat.mode", "对话模式", "llm", "enum",
            "Local=本地服务，Online=在线 OpenAI 兼容接口；与嵌入模型独立配置"),
        new("llm.chat.base_url", "对话端点", "llm", "string",
            "OpenAI 兼容 BaseUrl，如 https://open.bigmodel.cn/api/paas/v4"),
        new("llm.chat.model", "对话模型", "llm", "string",
            "如 glm-4.7"),
        new("llm.embedding.mode", "嵌入模式", "llm", "enum", "Local / Online，与对话模式独立"),
        new("llm.embedding.base_url", "嵌入端点", "llm", "string", "OpenAI 兼容地址，如 http://localhost:11434/v1"),
        new("llm.embedding.model", "嵌入模型", "llm", "string", "如 bge-m3；已有向量时需要重建并应用"),
        new("llm.embedding.dims", "向量维度", "llm", "int", "本轮固定为 1024，服务返回维度必须一致")
    ];

    /// <summary>静态配置作为默认基线（部署时的 appsettings / 环境变量）</summary>
    public static LlmRuntimeSettings FromOptions(LlmOptions o) => new()
    {
        ChatMode = o.Chat.Mode,
        ChatBaseUrl = o.Chat.BaseUrl,
        ChatModel = o.Chat.ChatModel,
        EmbeddingMode = o.Embedding.Mode,
        EmbeddingBaseUrl = o.Embedding.BaseUrl,
        EmbeddingModel = o.Embedding.EmbeddingModel,
        EmbeddingDims = o.Embedding.EmbeddingDims
    };

    /// <summary>把 sys_settings 覆盖项应用到默认配置（纯函数，可单测）。
    /// 非法模式静默回退默认，密钥不参与覆盖。</summary>
    public static LlmRuntimeSettings Apply(LlmRuntimeSettings defaults,
        IReadOnlyDictionary<string, JsonElement> overrides)
    {
        JsonElement? O(string key) => overrides.TryGetValue(key, out var v) ? v : null;
        string? Str(string key) => O(key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

        string Pick(string key, string fallback)
        {
            var s = Str(key);
            return string.IsNullOrWhiteSpace(s) ? fallback : s.Trim();
        }

        var mode = LlmModes.Normalize(Pick("llm.chat.mode", defaults.ChatMode), defaults.ChatMode);

        return defaults with
        {
            ChatMode = mode,
            ChatBaseUrl = Pick("llm.chat.base_url", defaults.ChatBaseUrl),
            ChatModel = Pick("llm.chat.model", defaults.ChatModel),
            EmbeddingMode = LlmModes.Normalize(Pick("llm.embedding.mode", defaults.EmbeddingMode), defaults.EmbeddingMode),
            EmbeddingBaseUrl = Pick("llm.embedding.base_url", defaults.EmbeddingBaseUrl),
            EmbeddingModel = Pick("llm.embedding.model", defaults.EmbeddingModel),
            EmbeddingDims = 1024
        };
    }

    /// <summary>合并当前生效的模型配置，ApiKey 始终只来自部署注入。</summary>
    public static LlmOptions Merge(LlmOptions baseline, LlmRuntimeSettings s)
    {
        var chatMode = string.IsNullOrWhiteSpace(s.ChatMode)
            ? baseline.Chat.Mode
            : LlmModes.Normalize(s.ChatMode, baseline.Chat.Mode);

        return new LlmOptions
        {
            Chat = new ChatLlmOptions
            {
                Mode = chatMode,
                BaseUrl = Or(s.ChatBaseUrl, baseline.Chat.BaseUrl),
                ChatModel = Or(s.ChatModel, baseline.Chat.ChatModel),
                ApiKey = baseline.Chat.ApiKey // 密钥绝不进配置中心
            },
            Embedding = new EmbeddingLlmOptions
            {
                Mode = Or(s.EmbeddingMode, baseline.Embedding.Mode),
                BaseUrl = Or(s.EmbeddingBaseUrl, baseline.Embedding.BaseUrl),
                EmbeddingModel = Or(s.EmbeddingModel, baseline.Embedding.EmbeddingModel),
                EmbeddingDims = 1024,
                ApiKey = baseline.Embedding.ApiKey
            }
        };

        static string Or(string runtime, string fallback) =>
            string.IsNullOrWhiteSpace(runtime) ? fallback : runtime.Trim();
    }

    /// <summary>当前生效的对话模型名（观测记录用）</summary>
    public static string ResolveChatModel(LlmOptions baseline, LlmRuntimeSettings s) =>
        Merge(baseline, s).Chat.ChatModel;
}

/// <summary>
/// 运行时模型配置提供者。定义在 AI 层（依赖倒置），由 Application 层实现（读 sys_settings）。
/// 与 IRagSettingsProvider 同款：实现是 Scoped（依赖 DbContext），单例消费者经 IServiceScopeFactory 解析。
/// </summary>
public interface ILlmSettingsProvider
{
    Task<LlmRuntimeSettings> GetAsync(CancellationToken ct = default);
}

/// <summary>未接配置中心时的静态实现（单测 / 独立运行场景）：全部沿用部署配置</summary>
public class StaticLlmSettingsProvider : ILlmSettingsProvider
{
    public static readonly StaticLlmSettingsProvider Empty = new();

    public Task<LlmRuntimeSettings> GetAsync(CancellationToken ct = default) =>
        Task.FromResult(LlmRuntimeSettings.Empty);
}
