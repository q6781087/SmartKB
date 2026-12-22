using System.Text.Json;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Common;
using SmartKB.Application.Features.Settings;
using SmartKB.Application.Services;

namespace SmartKB.Tests.Models;

/// <summary>
/// 模型运行时配置与切换测试：Chat / Embedding 双块解耦、Mode(Local/Online) 语义、
/// Merge 合并、sys_settings 覆盖与坏配置回退、读写/校验/重置闭环。用 InMemory DbContext。
/// </summary>
public class LlmSwitchingTests
{
    private static LlmOptions Baseline() => new()
    {
        Chat = new ChatLlmOptions
        {
            Mode = LlmModes.Online,
            BaseUrl = "https://open.bigmodel.cn/api/paas/v4",
            ChatModel = "glm-4.7",
            ApiKey = "chat-baseline"
        },
        Embedding = new EmbeddingLlmOptions
        {
            Mode = LlmModes.Local,
            BaseUrl = "http://localhost:11434/v1",
            EmbeddingModel = "bge-m3",
            EmbeddingDims = 1024,
            ApiKey = "ollama"
        }
    };

    private static Dictionary<string, JsonElement> O(params (string Key, string Json)[] pairs)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, json) in pairs)
        {
            using var doc = JsonDocument.Parse(json);
            result[key] = doc.RootElement.Clone();
        }
        return result;
    }

    // ---------- Merge：运行时设置合并进静态配置 ----------

    // 空运行时设置，合并结果与静态配置一致。
    [Fact]
    public void EmptyRuntimeSettings_PreserveDeploymentConfiguration()
    {
        var merged = LlmDefaults.Merge(Baseline(), LlmRuntimeSettings.Empty);

        Assert.Equal(LlmModes.Online, merged.Chat.Mode);
        Assert.Equal("glm-4.7", merged.Chat.ChatModel);
        Assert.Equal("chat-baseline", merged.Chat.ApiKey);
        Assert.Equal(LlmModes.Local, merged.Embedding.Mode);
        Assert.Equal("bge-m3", merged.Embedding.EmbeddingModel);
        Assert.Equal(1024, merged.Embedding.EmbeddingDims);
    }

    // 运行时覆盖，对话模式端点模型生效，ApiKey 与 Embedding 不受影响。
    [Fact]
    public void ChatOverrides_LeaveApiKeyAndEmbeddingSettingsUnchanged()
    {
        var merged = LlmDefaults.Merge(Baseline(), new LlmRuntimeSettings
        {
            ChatMode = LlmModes.Local,
            ChatBaseUrl = "http://127.0.0.1:5273/v1",
            ChatModel = "qwen2.5-7b-instruct-qnn-npu:3"
        });

        Assert.Equal(LlmModes.Local, merged.Chat.Mode);
        Assert.Equal("qwen2.5-7b-instruct-qnn-npu:3", merged.Chat.ChatModel);
        Assert.Equal("http://127.0.0.1:5273/v1", merged.Chat.BaseUrl);
        Assert.Equal("chat-baseline", merged.Chat.ApiKey); // 密钥绝不进配置中心
        Assert.Equal(LlmModes.Local, merged.Embedding.Mode);
        Assert.Equal("bge-m3", merged.Embedding.EmbeddingModel); // Embedding 不随对话切换
    }

    // 本地对话与在线嵌入的组合，两块独立保持。
    [Fact]
    public void MixedModes_KeepLocalChatAndOnlineEmbeddingsIndependent()
    {
        var baseline = Baseline();
        baseline.Chat.Mode = LlmModes.Local;
        baseline.Embedding.Mode = LlmModes.Online;
        baseline.Embedding.EmbeddingModel = "embedding-3";

        var merged = LlmDefaults.Merge(baseline, LlmRuntimeSettings.Empty);

        Assert.Equal(LlmModes.Local, merged.Chat.Mode);
        Assert.Equal(LlmModes.Online, merged.Embedding.Mode);
        Assert.Equal("embedding-3", merged.Embedding.EmbeddingModel);
    }

    // 非法模式，回退部署配置，不静默落到 Online。
    [Fact]
    public void InvalidMode_FallsBackToDeploymentConfiguration()
    {
        var merged = LlmDefaults.Merge(Baseline(), new LlmRuntimeSettings { ChatMode = "GPT-5" });

        Assert.Equal(LlmModes.Online, merged.Chat.Mode);
        Assert.Equal("glm-4.7", merged.Chat.ChatModel);
    }

    // ---------- Apply：sys_settings 覆盖应用（纯函数） ----------

    // 应用覆盖值时去除首尾空白，空值回退到默认配置。
    [Fact]
    public void Overrides_TrimValuesAndFallBackForBlankEntries()
    {
        var defaults = LlmDefaults.FromOptions(Baseline());
        var s = LlmDefaults.Apply(defaults, O(
            ("llm.chat.mode", "\"Local\""),
            ("llm.chat.model", "\"  qwen3:32b  \""),
            ("llm.chat.base_url", "\"\""))); // 空 = 未覆盖

        Assert.Equal(LlmModes.Local, s.ChatMode);
        Assert.Equal("qwen3:32b", s.ChatModel);
        Assert.Equal("https://open.bigmodel.cn/api/paas/v4", s.ChatBaseUrl);
    }

    // 覆盖值类型或模式无效时回退到默认配置，问答仍可继续。
    [Fact]
    public void InvalidOverrides_FallBackWithoutBreakingChat()
    {
        var defaults = LlmDefaults.FromOptions(Baseline());
        var s = LlmDefaults.Apply(defaults, O(
            ("llm.chat.mode", "123"),
            ("llm.chat.model", "null"),
            ("llm.mode", "\"Local\""))); // 旧键已废弃，不生效

        Assert.Equal(LlmModes.Online, s.ChatMode);
        Assert.Equal(defaults.ChatModel, s.ChatModel);
    }

    // 覆盖应用，嵌入配置可独立覆盖。
    [Fact]
    public void EmbeddingOverrides_ApplyIndependently()
    {
        var defaults = LlmDefaults.FromOptions(Baseline());
        var s = LlmDefaults.Apply(defaults, O(
            ("llm.embedding.mode", "\"Online\""),
            ("llm.embedding.model", "\"embedding-3\"")));

        Assert.Equal(LlmModes.Online, s.EmbeddingMode);
        Assert.Equal("embedding-3", s.EmbeddingModel);
        Assert.Equal(defaults.ChatModel, s.ChatModel);
    }

    // 解析当前模型名，跟随运行时对话配置。
    [Fact]
    public void CurrentModelName_FollowsRuntimeChatSettings()
    {
        var baseline = Baseline();
        Assert.Equal("glm-4.7", LlmDefaults.ResolveChatModel(baseline, LlmRuntimeSettings.Empty));
        Assert.Equal("qwen3:14b", LlmDefaults.ResolveChatModel(baseline,
            new LlmRuntimeSettings { ChatMode = LlmModes.Local, ChatModel = "qwen3:14b" }));
    }

    // ---------- BaseUrl 归一 ----------

    // 规范化 BaseUrl 时保留已有版本路径，为裸地址补上 /v1。
    [Fact]
    public void BaseUrl_PreservesVersionPathsAndAppendsV1ToBareHosts()
    {
        Assert.Equal("https://open.bigmodel.cn/api/paas/v4/",
            OpenAiEndpoint.Normalize("https://open.bigmodel.cn/api/paas/v4"));
        Assert.Equal("http://localhost:11434/v1/",
            OpenAiEndpoint.Normalize("http://localhost:11434"));
        Assert.Equal("http://127.0.0.1:5273/v1/",
            OpenAiEndpoint.Normalize("http://127.0.0.1:5273/v1/"));
    }

    // ---------- 配置项元数据 ----------

    // 描述符包含三项对话配置和四项嵌入配置，不包含密钥。
    [Fact]
    public void Descriptors_ExposeChatAndEmbeddingFieldsWithoutSecrets()
    {
        var keys = LlmDefaults.Descriptors.Select(d => d.Key).ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, k => Assert.StartsWith("llm.", k));
        Assert.Contains("llm.chat.mode", keys);
        Assert.Contains("llm.chat.base_url", keys);
        Assert.Contains("llm.chat.model", keys);
        Assert.Contains("llm.embedding.dims", keys);
        Assert.DoesNotContain(keys, k => k.Contains("key"));
        Assert.Equal(7, keys.Count);
    }

    // ---------- sys_settings 读写闭环 ----------

    // 更新模型配置，保存即生效，标记为数据库覆盖。
    [Fact]
    public async Task ModelUpdate_ImmediatelyAppliesDatabaseOverrides()
    {
        using var scope = new CqrsTestScope(isAdmin: true);

        await scope.Sender.SendAsync(new UpdateSettingsCommand(O(
            ("llm.chat.mode", "\"Local\""),
            ("llm.chat.model", "\"qwen2.5:14b\""))), TestContext.Current.CancellationToken);

        var llm = await scope.Runtime.GetLlmAsync(TestContext.Current.CancellationToken);
        Assert.Equal(LlmModes.Local, llm.ChatMode);
        Assert.Equal("qwen2.5:14b", llm.ChatModel);

        var all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(LlmModes.Local, all.Llm.ChatMode);
        Assert.Equal("database", all.Items.Single(i => i.Key == "llm.chat.mode").Source);
        Assert.Equal("default", all.Items.Single(i => i.Key == "llm.chat.base_url").Source);
        Assert.NotNull(all.Items.Single(i => i.Key == "llm.chat.model").UpdatedAt);
    }

    // 没有覆盖值时，GetLlmAsync 返回部署默认值及嵌入配置快照。
    [Fact]
    public async Task GetLlmAsync_ReturnsDeploymentDefaultsWithEmbeddingSnapshot()
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        var llm = await scope.Runtime.GetLlmAsync(TestContext.Current.CancellationToken);

        Assert.Equal(LlmModes.Online, llm.ChatMode);
        Assert.Equal("glm-4.7", llm.ChatModel);
        Assert.Equal(LlmModes.Local, llm.EmbeddingMode);
        Assert.Equal("bge-m3", llm.EmbeddingModel);
    }

    // 更新时遇到非法模式或 URL 会抛出业务异常，配置不落库。
    [Fact]
    public async Task InvalidModeOrUrl_RaisesBusinessErrorWithoutSaving()
    {
        using var scope = new CqrsTestScope(isAdmin: true);

        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("llm.chat.mode", "\"GPT-5\""))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("llm.chat.base_url", "\"ftp://x.example.com\""))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("llm.chat.base_url", "\"   \""))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("llm.chat.model", "\"\""))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("llm.chat.model", "123"))), TestContext.Current.CancellationToken));

        var all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.All(all.Items, i => Assert.Equal("default", i.Source));
    }

    // 重置会删除模型覆盖项并恢复部署默认值。
    [Fact]
    public async Task Reset_RemovesModelOverridesAndRestoresDeploymentDefaults()
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("llm.chat.mode", "\"Local\""))), TestContext.Current.CancellationToken);
        Assert.Equal(LlmModes.Local, (await scope.Runtime.GetLlmAsync(TestContext.Current.CancellationToken)).ChatMode);

        await scope.Sender.SendAsync(new ResetSettingsCommand(), TestContext.Current.CancellationToken);

        var llm = await scope.Runtime.GetLlmAsync(TestContext.Current.CancellationToken);
        Assert.Equal(LlmModes.Online, llm.ChatMode);
        Assert.Equal("glm-4.7", llm.ChatModel);

        var all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.All(all.Items, i => Assert.Equal("default", i.Source));
    }

    // 模型与 RAG 配置，保存互不影响，重置一起清空。
    [Fact]
    public async Task ModelAndRagSettings_SaveIndependentlyAndResetTogether()
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("llm.chat.mode", "\"Local\""))), TestContext.Current.CancellationToken);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.top_k", "12"))), TestContext.Current.CancellationToken);

        var all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(LlmModes.Local, all.Llm.ChatMode);
        Assert.Equal(12, all.Effective.TopK);

        await scope.Sender.SendAsync(new ResetSettingsCommand(), TestContext.Current.CancellationToken);
        all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(LlmModes.Online, all.Llm.ChatMode);
        Assert.Equal(RagDefaults.Instance.TopK, all.Effective.TopK);
    }

    // ---------- 缓存 ----------

    // 模型缓存写入后可命中，调用 Invalidate 后失效。
    [Fact]
    public void ModelCache_ReturnsStoredSettingsUntilInvalidated()
    {
        var cache = new SettingsCache();
        Assert.Null(cache.GetLlm());

        var s = cache.SetLlm(new LlmRuntimeSettings { ChatMode = LlmModes.Local });
        Assert.Same(s, cache.GetLlm());

        cache.Invalidate();
        Assert.Null(cache.GetLlm());
        Assert.Null(cache.Get()); // RAG 与 LLM 缓存一起失效
    }
}
