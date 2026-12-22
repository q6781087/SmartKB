using System.Text.Json;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Common;
using SmartKB.Application.Features.Settings;
using SmartKB.Application.Services;

namespace SmartKB.Tests.Retrieval;

/// <summary>
/// P1 配置中心测试：覆盖值解析/回退、白名单与范围校验、缓存失效、sys_settings 读写闭环。
/// 用 InMemory DbContext，不触碰真实 PostgreSQL。
/// </summary>
public class RagSettingsTests
{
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

    // 按类型应用覆盖值，未覆盖的设置保留默认值。
    [Fact]
    public void TypedOverrides_PreserveDefaultsForUnspecifiedSettings()
    {
        var s = SettingsService.Apply(RagDefaults.Instance, O(
            ("rag.top_k", "12"),
            ("rag.hybrid_enabled", "true"),
            ("rag.rerank_provider", "\"Api\""),
            ("rag.system_prompt", "\"你是合同助手\""),
            ("rag.temperature", "0.7")));

        Assert.Equal(12, s.TopK);
        Assert.True(s.HybridEnabled);
        Assert.Equal("Api", s.RerankProvider);
        Assert.Equal("你是合同助手", s.SystemPrompt);
        Assert.Equal(0.7f, s.Temperature);
        Assert.Equal(RagDefaults.Instance.MaxOutputTokens, s.MaxOutputTokens); // 未覆盖
        Assert.False(s.RerankEnabled); // 默认关闭
    }

    // 设置类型错误或键名未知时使用默认值，问答仍可继续。
    [Fact]
    public void InvalidTypesAndUnknownKeys_FallBackToDefaults()
    {
        var s = SettingsService.Apply(RagDefaults.Instance, O(
            ("rag.top_k", "\"abc\""),
            ("rag.hybrid_enabled", "1"),        // bool 只认 true/false
            ("rag.temperature", "\"hot\""),
            ("unknown.key", "999")));

        Assert.Equal(RagDefaults.Instance.TopK, s.TopK);
        Assert.Equal(RagDefaults.Instance.HybridEnabled, s.HybridEnabled);
        Assert.Equal(RagDefaults.Instance.Temperature, s.Temperature);
    }

    // 越界数值，被夹到合法区间。
    [Fact]
    public void NumericSettings_ClampToAllowedRange()
    {
        var s = SettingsService.Apply(RagDefaults.Instance, O(
            ("rag.top_k", "999"),
            ("rag.candidate_top_k", "-5"),
            ("rag.rerank_top_n", "999"),
            ("rag.temperature", "9"),
            ("rag.max_output_tokens", "1")));

        Assert.Equal(30, s.TopK);
        Assert.Equal(1, s.CandidateTopK);
        Assert.Equal(50, s.RerankTopN);
        Assert.Equal(2f, s.Temperature);
        Assert.Equal(128, s.MaxOutputTokens);
    }

    // 数值设置为 null 时清除覆盖并恢复默认值。
    [Fact]
    public void NullNumericValue_ClearsOverrideAndRestoresDefault()
    {
        var s = SettingsService.Apply(RagDefaults.Instance, O(
            ("rag.temperature", "null"),
            ("rag.max_output_tokens", "null")));

        Assert.Equal(RagDefaults.Instance.Temperature, s.Temperature);
        Assert.Equal(RagDefaults.Instance.MaxOutputTokens, s.MaxOutputTokens);
    }

    // 配置描述符的键名唯一，且前缀均在白名单内。
    [Fact]
    public void Descriptors_UseUniqueKeysWithAllowedPrefixes()
    {
        var keys = RagDefaults.Descriptors.Select(d => d.Key).ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, k => Assert.StartsWith("rag.", k));
        Assert.Contains(keys, k => k == "rag.system_prompt");
        Assert.Contains(keys, k => k == "rag.hybrid_enabled");
        Assert.All(RagDefaults.Descriptors, d =>
            Assert.Contains(d.Type, new[] { "string", "bool", "int", "number", "enum" }));
    }

    // 默认值 JSON，与生效值一致。
    [Fact]
    public void DefaultJson_MatchesEffectiveSettings()
    {
        Assert.Equal(8, SettingsService.DefaultValue("rag.top_k", RagDefaults.Instance).GetInt32());
        Assert.False(SettingsService.DefaultValue("rag.hybrid_enabled", RagDefaults.Instance).GetBoolean());
    }

    // 缓存写入后可命中，失效后版本号递增。
    [Fact]
    public void Cache_InvalidatesStoredValueAndIncrementsVersion()
    {
        var cache = new SettingsCache();
        var v0 = cache.Version;

        var s = cache.Set(RagDefaults.Instance);
        Assert.Same(s, cache.Get());
        Assert.Equal(v0, s.Version);

        cache.Invalidate();
        Assert.Null(cache.Get());
        Assert.Equal(v0 + 1, cache.Version);
        Assert.Equal(v0 + 1, cache.Set(RagDefaults.Instance).Version);
    }

    // 保存前启动的慢查询不能覆盖提交后的缓存。
    [Fact]
    public void StaleRead_CannotOverwriteCacheAfterCommit()
    {
        var cache = new SettingsCache();
        var oldVersion = cache.Version;
        cache.Invalidate();
        var saved = cache.Set(RagDefaults.Instance with { TopK = 17 }, cache.Version);
        var stale = cache.Set(RagDefaults.Instance, oldVersion);
        Assert.Equal(oldVersion, stale.Version);
        Assert.Same(saved, cache.Get());
        Assert.Equal(17, cache.Get()!.TopK);
    }

    // 更新时遇到未知键或非法值会抛出业务异常，配置不落库。
    [Fact]
    public async Task Update_RejectsUnknownKeysAndInvalidValuesWithoutSaving()
    {
        using var scope = new CqrsTestScope(isAdmin: true);

        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("evil.key", "1"))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.top_k", "\"abc\""))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.top_k", "999"))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.rerank_provider", "\"Unknown\""))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.temperature", "3.5"))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(new Dictionary<string, JsonElement>()), TestContext.Current.CancellationToken));

        var all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(RagDefaults.Instance.TopK, all.Effective.TopK);
        Assert.All(all.Items, i => Assert.Equal("default", i.Source));
    }

    // 配置保存后立即生效并标记为数据库覆盖。
    [Fact]
    public async Task Save_AppliesDatabaseOverridesImmediately()
    {
        using var scope = new CqrsTestScope(isAdmin: true);

        var effective = await scope.Sender.SendAsync(new UpdateSettingsCommand(O(
            ("rag.top_k", "12"),
            ("rag.system_prompt", "\"只依据合同回答\""),
            ("rag.hybrid_enabled", "true"))), TestContext.Current.CancellationToken);

        Assert.Equal(12, effective.TopK);
        Assert.Equal("只依据合同回答", effective.SystemPrompt);
        Assert.True(effective.HybridEnabled);

        var all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(12, all.Effective.TopK);
        Assert.Equal("database", all.Items.Single(i => i.Key == "rag.top_k").Source);
        Assert.Equal("default", all.Items.Single(i => i.Key == "rag.rerank_enabled").Source);
        Assert.NotNull(all.Items.Single(i => i.Key == "rag.top_k").UpdatedAt);
    }

    // null 数值可保存，生效值回退默认。
    [Fact]
    public async Task Save_AllowsNullNumbersAndFallsBackToDefaults()
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.temperature", "1.5"))), TestContext.Current.CancellationToken);
        Assert.Equal(1.5f, (await scope.Runtime.GetAsync(TestContext.Current.CancellationToken)).Temperature);

        var effective = await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.temperature", "null"))), TestContext.Current.CancellationToken);
        Assert.Equal(RagDefaults.Instance.Temperature, effective.Temperature);
    }

    // 重置时删除所有覆盖项并恢复默认值。
    [Fact]
    public async Task Reset_RemovesAllOverridesAndRestoresDefaults()
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.top_k", "20"), ("rag.rerank_enabled", "true"))), TestContext.Current.CancellationToken);
        Assert.Equal(20, (await scope.Runtime.GetAsync(TestContext.Current.CancellationToken)).TopK);

        var effective = await scope.Sender.SendAsync(new ResetSettingsCommand(), TestContext.Current.CancellationToken);
        Assert.Equal(RagDefaults.Instance.TopK, effective.TopK);
        Assert.False(effective.RerankEnabled);

        var all = await scope.Sender.SendAsync(new GetSettingsQuery(), TestContext.Current.CancellationToken);
        Assert.All(all.Items, i => Assert.Equal("default", i.Source));
    }
}
