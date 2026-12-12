using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Services;
using SmartKB.Application;
using SmartKB.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Tests;

public class ModelManagementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static SmartKbDbContext NewDb() => new(new DbContextOptionsBuilder<SmartKbDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private static LlmOptions Baseline() => new()
    {
        Chat = new() { Mode = "Local", BaseUrl = "http://localhost:7001/v1", ChatModel = "old-chat", ApiKey = "secret-chat" },
        Embedding = new() { Mode = "Local", BaseUrl = "http://localhost:7002/v1", EmbeddingModel = "old-embed", ApiKey = "secret-embedding" }
    };
    private static Dictionary<string, JsonElement> Updates(params (string Key, object Value)[] items) =>
        items.ToDictionary(x => x.Key, x => JsonSerializer.SerializeToElement(x.Value));
    private static SettingsService Settings(SmartKbDbContext db) => new(
        new SettingsStore(db), new EmbeddingRebuildStore(db),
        new ConfigurationBuilder().Build(), new SettingsCache(), Baseline());

    private static EmbeddingRebuildService Worker(SmartKbDbContext db, IEmbeddingProviderFactory factory) =>
        new(new EmbeddingRebuildStore(db), new SettingsStore(db), factory, Baseline(), new SettingsCache());

    private static Task<EmbeddingRebuildJob?> LatestAsync(SmartKbDbContext db, CancellationToken ct) =>
        new EmbeddingRebuildStore(db).GetLatestJobAsync(ct);

    [Fact]
    public async Task 首次导入_页面值优先_旧Aspire值导入_幂等且不保存密钥()
    {
        await using var db = NewDb();
        db.Settings.Add(new SysSetting { Key = "llm.chat.model", ValueJson = "\"page-chat\"" });
        await db.SaveChangesAsync(Ct);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartKB:LegacyModelConfig"] = JsonSerializer.Serialize(Updates(
                ("llm.chat.model", "aspire-chat"), ("llm.embedding.model", "aspire-embed"),
                ("llm.embedding.api_key", "DO-NOT-IMPORT")))
        }).Build();
        var migration = new ModelConfigurationMigration(new SettingsStore(db), Baseline(), config);
        await migration.RunAsync(Ct);
        await migration.RunAsync(Ct);
        var values = await db.Settings.ToListAsync(Ct);
        Assert.Equal("\"page-chat\"", values.Single(s => s.Key == "llm.chat.model").ValueJson);
        Assert.Equal("\"aspire-embed\"", values.Single(s => s.Key == "llm.embedding.model").ValueJson);
        Assert.Equal(8, values.Count);
        Assert.DoesNotContain(values, s => s.Key.Contains("api_key") || s.ValueJson.Contains("secret") || s.ValueJson.Contains("DO-NOT-IMPORT"));
    }

    [Fact]
    public async Task 空库直接应用_有分块时暂存_对话仍立即生效()
    {
        await using var db = NewDb();
        var settings = Settings(db);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "first-embed")), Ct);
        Assert.Equal("first-embed", (await settings.GetLlmAsync(Ct)).EmbeddingModel);
        db.Chunks.Add(new KbChunk { Content = "原文", DocumentId = 1, KbId = 1 });
        await db.SaveChangesAsync(Ct);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "second-embed"), ("llm.chat.model", "new-chat")), Ct);
        var response = await settings.GetAllAsync(Ct);
        Assert.Equal("first-embed", response.Llm.EmbeddingModel);
        Assert.Equal("new-chat", response.Llm.ChatModel);
        Assert.Equal("pending", response.EmbeddingRebuild!.Status);
        Assert.Equal("second-embed", response.Items.Single(s => s.Key == "llm.embedding.model").Value.GetString());
        Assert.True(response.EmbeddingKeyConfigured);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(response));
    }

    [Fact]
    public async Task 重建失败保留原模型_重试复用已完成批次_保持分块和引用()
    {
        await using var db = NewDb();
        for (var i = 1; i <= 34; i++) db.Chunks.Add(new KbChunk { Id = i, Content = "分块" + i, DocumentId = 5, KbId = 2 });
        await db.SaveChangesAsync(Ct);
        var settings = Settings(db);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "next-embed")), Ct);
        var factory = new EmbeddingFactory { FailOnCall = 2 };
        var worker = Worker(db, factory);
        await worker.QueueAsync(Ct);
        await worker.RunOnceAsync(Ct);
        Assert.Equal("failed", (await LatestAsync(db, Ct))!.Status);
        Assert.Equal(32, await db.EmbeddingRebuildVectors.CountAsync(Ct));
        Assert.Equal("old-embed", (await settings.GetLlmAsync(Ct)).EmbeddingModel);
        factory.FailOnCall = 0;
        await worker.QueueAsync(Ct);
        await worker.RunOnceAsync(Ct);
        Assert.Equal("completed", (await LatestAsync(db, Ct))!.Status);
        Assert.Equal("next-embed", (await settings.GetLlmAsync(Ct)).EmbeddingModel);
        Assert.Equal(3, factory.Calls);
        Assert.Equal(34, await db.Chunks.CountAsync(Ct));
        Assert.Equal("分块1", (await db.Chunks.FindAsync([1L], Ct))!.Content);
        Assert.All(await db.Chunks.ToListAsync(Ct), c => Assert.Equal(5, c.DocumentId));
        Assert.Empty(await db.EmbeddingRebuildVectors.ToListAsync(Ct));
    }

    [Fact]
    public async Task 重建期间新增与删除分块_激活前追平_可恢复running任务()
    {
        await using var db = NewDb();
        db.Chunks.Add(new KbChunk { Id = 1, Content = "旧分块" });
        await db.SaveChangesAsync(Ct);
        var settings = Settings(db);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "next")), Ct);
        var job = (await LatestAsync(db, Ct))!;
        job.Status = "running"; // 模拟上次进程中断。
        await db.SaveChangesAsync(Ct);
        var factory = new EmbeddingFactory
        {
            BeforeReply = async call =>
            {
                if (call != 1) return;
                db.Chunks.Remove((await db.Chunks.FindAsync([1L], Ct))!);
                db.Chunks.Add(new KbChunk { Id = 2, Content = "新分块" });
                await db.SaveChangesAsync(Ct);
            }
        };
        await Worker(db, factory).RunOnceAsync(Ct);
        Assert.Equal(2, factory.Calls);
        Assert.Equal("completed", job.Status);
        Assert.Equal(1, job.Completed);
        Assert.Equal("next", (await settings.GetLlmAsync(Ct)).EmbeddingModel);
    }

    [Fact]
    public async Task 待应用配置可以继续编辑_队列中禁止修改与重置_取消不改变生效值()
    {
        await using var db = NewDb();
        db.Chunks.Add(new KbChunk { Content = "text" });
        await db.SaveChangesAsync(Ct);
        var settings = Settings(db);
        await settings.UpdateAsync(Updates(("llm.embedding.base_url", "http://localhost:9000/v1")), Ct);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "new")), Ct);
        var pending = ModelConfiguration.ReadPending((await LatestAsync(db, Ct))!);
        Assert.Equal("http://localhost:9000/v1", pending["llm.embedding.base_url"].GetString());
        var worker = Worker(db, new EmbeddingFactory());
        await worker.CancelAsync(Ct);
        Assert.Equal("old-embed", (await settings.GetLlmAsync(Ct)).EmbeddingModel);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "new")), Ct);
        await worker.QueueAsync(Ct);
        await Assert.ThrowsAsync<BusinessRuleException>(() => settings.UpdateAsync(Updates(("llm.embedding.model", "another")), Ct));
        await Assert.ThrowsAsync<BusinessRuleException>(() => settings.ResetAsync(Ct));
    }

    [Fact]
    public async Task 恢复默认值不能绕过重建()
    {
        await using var db = NewDb();
        var settings = Settings(db);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "custom")), Ct);
        db.Chunks.Add(new KbChunk { Content = "text" });
        await db.SaveChangesAsync(Ct);
        await settings.ResetAsync(Ct);
        Assert.Equal("custom", (await settings.GetLlmAsync(Ct)).EmbeddingModel);
        var pending = ModelConfiguration.ReadPending((await LatestAsync(db, Ct))!);
        Assert.Equal("old-embed", pending["llm.embedding.model"].GetString());
    }

    [Theory]
    [InlineData("llm.embedding.dims", "768")]
    [InlineData("llm.embedding.dims", "null")]
    [InlineData("llm.embedding.dims", "1024.5")]
    [InlineData("llm.embedding.base_url", "\"http://user:password@localhost/v1\"")]
    [InlineData("llm.embedding.base_url", "\"http://localhost/v1?api_key=secret\"")]
    [InlineData("llm.embedding.mode", "\"unknown\"")]
    public async Task 非法模型参数被拒绝且不落库(string key, string json)
    {
        await using var db = NewDb();
        await Assert.ThrowsAsync<BusinessRuleException>(() => Settings(db).UpdateAsync(
            new() { [key] = JsonSerializer.Deserialize<JsonElement>(json) }, Ct));
        Assert.Empty(await db.Settings.ToListAsync(Ct));
    }

    [Fact]
    public async Task 模型响应维度不符_任务失败且不激活()
    {
        await using var db = NewDb();
        db.Chunks.Add(new KbChunk { Content = "text" });
        await db.SaveChangesAsync(Ct);
        var settings = Settings(db);
        await settings.UpdateAsync(Updates(("llm.embedding.model", "wrong-dims")), Ct);
        var worker = Worker(db, new EmbeddingFactory { Dimensions = 768 });
        await worker.QueueAsync(Ct);
        await worker.RunOnceAsync(Ct);
        Assert.Equal("failed", (await LatestAsync(db, Ct))!.Status);
        Assert.Equal("old-embed", (await settings.GetLlmAsync(Ct)).EmbeddingModel);
    }

    private sealed class EmbeddingFactory : HttpMessageHandler, IHttpClientFactory, IEmbeddingProviderFactory
    {
        public int Calls { get; private set; }
        public int FailOnCall { get; set; }
        public int Dimensions { get; init; } = 1024;
        public Func<int, Task>? BeforeReply { get; init; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        /// <summary>按待应用配置快照造一次性 Provider，等价于生产侧的 EmbeddingProviderFactory</summary>
        public IEmbeddingProvider Create(LlmOptions options) =>
            new SmartKB.AI.Embedding.OpenAiEmbeddingProvider(this, options);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (BeforeReply is not null) await BeforeReply(Calls);
            if (Calls == FailOnCall) return new(HttpStatusCode.BadRequest);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var count = body.RootElement.GetProperty("input").GetArrayLength();
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { data = Enumerable.Range(0, count).Select(i =>
                    new { index = i, embedding = Enumerable.Repeat(0.25f, Dimensions).ToArray() }) })
            };
        }
    }
}
