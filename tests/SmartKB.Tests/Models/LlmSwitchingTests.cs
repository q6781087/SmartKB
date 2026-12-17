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

    [Fact]
    public void 空运行时设置_合并结果与静态配置一致()
    {
        var merged = LlmDefaults.Merge(Baseline(), LlmRuntimeSettings.Empty);

        Assert.Equal(LlmModes.Online, merged.Chat.Mode);
        Assert.Equal("glm-4.7", merged.Chat.ChatModel);
        Assert.Equal("chat-baseline", merged.Chat.ApiKey);
        Assert.Equal(LlmModes.Local, merged.Embedding.Mode);
        Assert.Equal("bge-m3", merged.Embedding.EmbeddingModel);
        Assert.Equal(1024, merged.Embedding.EmbeddingDims);
    }

    [Fact]
    public void 运行时覆盖_对话模式端点模型生效_ApiKey与Embedding不受影响()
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

    [Fact]
    public void 本地对话与在线嵌入的组合_两块独立保持()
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

    [Fact]
    public void 非法模式_回退部署配置_不静默落到Online()
    {
        var merged = LlmDefaults.Merge(Baseline(), new LlmRuntimeSettings { ChatMode = "GPT-5" });

        Assert.Equal(LlmModes.Online, merged.Chat.Mode);
        Assert.Equal("glm-4.7", merged.Chat.ChatModel);
    }

    // ---------- Apply：sys_settings 覆盖应用（纯函数） ----------

    [Fact]
    public void 覆盖应用_值生效_留空回退默认_首尾空白剔除()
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

    [Fact]
    public void 覆盖应用_坏类型与非法模式_静默回退不拖垮问答()
    {
        var defaults = LlmDefaults.FromOptions(Baseline());
        var s = LlmDefaults.Apply(defaults, O(
            ("llm.chat.mode", "123"),
            ("llm.chat.model", "null"),
            ("llm.mode", "\"Local\""))); // 旧键已废弃，不生效

        Assert.Equal(LlmModes.Online, s.ChatMode);
        Assert.Equal(defaults.ChatModel, s.ChatModel);
    }

    [Fact]
    public void 覆盖应用_嵌入配置可独立覆盖()
    {
        var defaults = LlmDefaults.FromOptions(Baseline());
        var s = LlmDefaults.Apply(defaults, O(
            ("llm.embedding.mode", "\"Online\""),
            ("llm.embedding.model", "\"embedding-3\"")));

        Assert.Equal(LlmModes.Online, s.EmbeddingMode);
        Assert.Equal("embedding-3", s.EmbeddingModel);
        Assert.Equal(defaults.ChatModel, s.ChatModel);
    }

    [Fact]
    public void 解析当前模型名_跟随运行时对话配置()
    {
        var baseline = Baseline();
        Assert.Equal("glm-4.7", LlmDefaults.ResolveChatModel(baseline, LlmRuntimeSettings.Empty));
        Assert.Equal("qwen3:14b", LlmDefaults.ResolveChatModel(baseline,
            new LlmRuntimeSettings { ChatMode = LlmModes.Local, ChatModel = "qwen3:14b" }));
    }

    // ---------- BaseUrl 归一 ----------

    [Fact]
    public void BaseUrl归一_版本路径保持_裸地址补v1()
    {
        Assert.Equal("https://open.bigmodel.cn/api/paas/v4/",
            OpenAiEndpoint.Normalize("https://open.bigmodel.cn/api/paas/v4"));
        Assert.Equal("http://localhost:11434/v1/",
            OpenAiEndpoint.Normalize("http://localhost:11434"));
        Assert.Equal("http://127.0.0.1:5273/v1/",
            OpenAiEndpoint.Normalize("http://127.0.0.1:5273/v1/"));
    }

    // ---------- 配置项元数据 ----------

    [Fact]
    public void 描述符_对话三项与嵌入四项_不包含密钥()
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

    [Fact]
    public async Task 更新模型配置_保存即生效_标记为数据库覆盖()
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

    [Fact]
    public async Task GetLlmAsync_未覆盖时返回部署默认值_含Embedding快照()
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        var llm = await scope.Runtime.GetLlmAsync(TestContext.Current.CancellationToken);

        Assert.Equal(LlmModes.Online, llm.ChatMode);
        Assert.Equal("glm-4.7", llm.ChatModel);
        Assert.Equal(LlmModes.Local, llm.EmbeddingMode);
        Assert.Equal("bge-m3", llm.EmbeddingModel);
    }

    [Fact]
    public async Task 更新_非法模式与非法URL_抛业务异常且不落库()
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

    [Fact]
    public async Task 重置_删除llm覆盖_回到部署默认()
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

    [Fact]
    public async Task 模型与RAG配置_保存互不影响_重置一起清空()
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

    [Fact]
    public void LLM缓存_Set后命中_Invalidate后失效()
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
