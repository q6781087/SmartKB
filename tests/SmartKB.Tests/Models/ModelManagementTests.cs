using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Features.Settings;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Infrastructure;
using SmartKB.Application.Common;

namespace SmartKB.Tests.Models;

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
    private static EmbeddingRebuildService Worker(SmartKbDbContext db, IEmbeddingProviderFactory factory) =>
        new(new EmbeddingRebuildStore(db), new SettingsStore(db), factory, Baseline(), new SettingsCache());

    private static Task<EmbeddingRebuildJob?> LatestAsync(SmartKbDbContext db, CancellationToken ct) =>
        new EmbeddingRebuildStore(db).GetLatestJobAsync(ct);

    // 直接调度六个管理请求仍需系统管理员。
    [Fact]
    public async Task DirectDispatch_RequiresAdminForAllSixManagementRequests()
    {
        using var scope = new CqrsTestScope();
        var sender = scope.Sender;
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new GetSettingsQuery(), Ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new UpdateSettingsCommand(Updates(("rag.top_k", 9))), Ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new ResetSettingsCommand(), Ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new QueueEmbeddingRebuildCommand(), Ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new CancelEmbeddingRebuildCommand(), Ct));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await sender.SendAsync(new TestModelConnectionCommand(new("chat", "Local", "http://model.test", "test")), Ct));
        Assert.False(scope.Db.ChangeTracker.HasChanges());
        Assert.Equal(0, scope.Cache.Version);
    }

    // 非待应用或失败状态不允许重复排队或放弃。
    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("completed")]
    [InlineData("cancelled")]
    public async Task RebuildCommands_RequirePendingOrFailedStatusToQueueOrDiscard(string status)
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        var job = new EmbeddingRebuildJob { Status = status };
        scope.Db.EmbeddingRebuildJobs.Add(job);
        await scope.Db.SaveChangesAsync(Ct);
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new QueueEmbeddingRebuildCommand(), Ct));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new CancelEmbeddingRebuildCommand(), Ct));
        Assert.Equal(status, job.Status);
        Assert.False(scope.Db.ChangeTracker.HasChanges());
    }

    // 批量校验失败保留待重建任务与缓存，成功后才刷新。
    [Fact]
    public async Task BatchValidationFailure_PreservesPendingRebuildAndCacheUntilSuccess()
    {
        using var scope = new CqrsTestScope(isAdmin: true);
        scope.Db.Chunks.Add(new KbChunk { Content = "原文" });
        await scope.Db.SaveChangesAsync(Ct);
        var prior = await scope.Sender.SendAsync(new UpdateSettingsCommand(
            Updates(("RAG.TOP_K", 11), ("llm.embedding.model", "pending"))), Ct);
        var pending = (await LatestAsync(scope.Db, Ct))!;
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(
                ("rag.top_k", 19), ("llm.embedding.model", "invalid"), ("llm.embedding.dims", 768))), Ct));
        Assert.Same(prior, scope.Cache.Get());
        Assert.Equal(11, prior.TopK);
        Assert.Equal("pending", pending.Status);
        Assert.Single(await scope.Db.EmbeddingRebuildJobs.ToListAsync(Ct));
        Assert.False(scope.Db.ChangeTracker.HasChanges());
        var saved = await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("rag.top_k", 17))), Ct);
        Assert.Equal(prior.Version + 1, saved.Version);
        Assert.Equal(17, (await scope.Runtime.GetAsync(Ct)).TopK);
    }

    // 旧 Aspire 参数仅补齐缺失值，重复导入不覆盖页面配置，也不保存密钥。
    [Fact]
    public async Task LegacyImport_PreservesOverridesAndSkipsSecretsOnRepeatedRuns()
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
        var store = new SettingsStore(db);
        var migration = new ModelConfigurationMigration(store, Baseline(), config);
        Assert.False(await ModelConfiguration.IsInitializedAsync(store, Ct));
        await migration.RunAsync(Ct);
        Assert.True(await ModelConfiguration.IsInitializedAsync(store, Ct));
        await migration.RunAsync(Ct);
        var values = await db.Settings.ToListAsync(Ct);
        Assert.Equal("\"page-chat\"", values.Single(s => s.Key == "llm.chat.model").ValueJson);
        Assert.Equal("\"aspire-embed\"", values.Single(s => s.Key == "llm.embedding.model").ValueJson);
        Assert.Equal(8, values.Count);
        Assert.DoesNotContain(values, s => s.Key.Contains("api_key") || s.ValueJson.Contains("secret") || s.ValueJson.Contains("DO-NOT-IMPORT"));
    }

    // 空库直接应用，有分块时暂存，对话仍立即生效。
    [Fact]
    public async Task EmbeddingChanges_StageOnlyWhenChunksExistAndApplyChatImmediately()
    {
        await using var db = NewDb();
        using var scope = new CqrsTestScope(db: db, isAdmin: true, baseline: Baseline());
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "first-embed"))), Ct);
        Assert.Equal("first-embed", (await scope.Runtime.GetLlmAsync(Ct)).EmbeddingModel);
        db.Chunks.Add(new KbChunk { Content = "原文", DocumentId = 1, KbId = 1 });
        await db.SaveChangesAsync(Ct);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "second-embed"), ("llm.chat.model", "new-chat"))), Ct);
        var response = await scope.Sender.SendAsync(new GetSettingsQuery(), Ct);
        Assert.Equal("first-embed", response.Llm.EmbeddingModel);
        Assert.Equal("new-chat", response.Llm.ChatModel);
        Assert.Equal("pending", response.EmbeddingRebuild!.Status);
        Assert.Equal("second-embed", response.Items.Single(s => s.Key == "llm.embedding.model").Value.GetString());
        Assert.True(response.EmbeddingKeyConfigured);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(response));
    }

    // 重建失败保留原模型，重试复用已完成批次，保持分块和引用。
    [Fact]
    public async Task RebuildRetry_ReusesCompletedBatchesAndPreservesModelChunksAndCitations()
    {
        await using var db = NewDb();
        for (var i = 1; i <= 34; i++) db.Chunks.Add(new KbChunk { Id = i, Content = "分块" + i, DocumentId = 5, KbId = 2 });
        await db.SaveChangesAsync(Ct);
        using var scope = new CqrsTestScope(db: db, isAdmin: true, baseline: Baseline());
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "next-embed"))), Ct);
        var factory = new EmbeddingFactory { FailOnCall = 2 };
        var worker = Worker(db, factory);
        await scope.Sender.SendAsync(new QueueEmbeddingRebuildCommand(), Ct);
        await worker.RunOnceAsync(Ct);
        Assert.Equal("failed", (await LatestAsync(db, Ct))!.Status);
        Assert.Equal(32, await db.EmbeddingRebuildVectors.CountAsync(Ct));
        Assert.Equal("old-embed", (await scope.Runtime.GetLlmAsync(Ct)).EmbeddingModel);
        factory.FailOnCall = 0;
        await scope.Sender.SendAsync(new QueueEmbeddingRebuildCommand(), Ct);
        await worker.RunOnceAsync(Ct);
        Assert.Equal("completed", (await LatestAsync(db, Ct))!.Status);
        Assert.Equal("next-embed", (await scope.Runtime.GetLlmAsync(Ct)).EmbeddingModel);
        Assert.Equal(3, factory.Calls);
        Assert.Equal(34, await db.Chunks.CountAsync(Ct));
        Assert.Equal("分块1", (await db.Chunks.FindAsync([1L], Ct))!.Content);
        Assert.All(await db.Chunks.ToListAsync(Ct), c => Assert.Equal(5, c.DocumentId));
        Assert.Empty(await db.EmbeddingRebuildVectors.ToListAsync(Ct));
    }

    // 重建期间新增与删除分块，激活前追平，可恢复 running 任务。
    [Fact]
    public async Task ResumedRebuild_ReconcilesAddedAndDeletedChunksBeforeActivation()
    {
        await using var db = NewDb();
        db.Chunks.Add(new KbChunk { Id = 1, Content = "旧分块" });
        await db.SaveChangesAsync(Ct);
        using var scope = new CqrsTestScope(db: db, isAdmin: true, baseline: Baseline());
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "next"))), Ct);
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
        Assert.Equal("next", (await scope.Runtime.GetLlmAsync(Ct)).EmbeddingModel);
    }

    // 待应用配置可以继续编辑，队列中禁止修改与重置，取消不改变生效值。
    [Fact]
    public async Task PendingSettings_AllowEditsUntilQueuedAndPreserveActiveValuesOnCancel()
    {
        await using var db = NewDb();
        db.Chunks.Add(new KbChunk { Content = "text" });
        await db.SaveChangesAsync(Ct);
        using var scope = new CqrsTestScope(db: db, isAdmin: true, baseline: Baseline());
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.base_url", "http://localhost:9000/v1"))), Ct);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "new"))), Ct);
        var pending = ModelConfiguration.ReadPending((await LatestAsync(db, Ct))!);
        Assert.Equal("http://localhost:9000/v1", pending["llm.embedding.base_url"].GetString());
        await scope.Sender.SendAsync(new CancelEmbeddingRebuildCommand(), Ct);
        Assert.Equal("old-embed", (await scope.Runtime.GetLlmAsync(Ct)).EmbeddingModel);
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "new"))), Ct);
        await scope.Sender.SendAsync(new QueueEmbeddingRebuildCommand(), Ct);
        await Assert.ThrowsAsync<BusinessRuleException>(async () => await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "another"))), Ct));
        await Assert.ThrowsAsync<BusinessRuleException>(async () => await scope.Sender.SendAsync(new ResetSettingsCommand(), Ct));
    }

    // 恢复默认值不能绕过重建。
    [Fact]
    public async Task RestoreDefaults_CannotBypassRebuild()
    {
        await using var db = NewDb();
        using var scope = new CqrsTestScope(db: db, isAdmin: true, baseline: Baseline());
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "custom"))), Ct);
        db.Chunks.Add(new KbChunk { Content = "text" });
        await db.SaveChangesAsync(Ct);
        await scope.Sender.SendAsync(new ResetSettingsCommand(), Ct);
        Assert.Equal("custom", (await scope.Runtime.GetLlmAsync(Ct)).EmbeddingModel);
        var pending = ModelConfiguration.ReadPending((await LatestAsync(db, Ct))!);
        Assert.Equal("old-embed", pending["llm.embedding.model"].GetString());
    }

    // 非法模型参数被拒绝且不落库。
    [Theory]
    [InlineData("llm.embedding.dims", "768")]
    [InlineData("llm.embedding.dims", "null")]
    [InlineData("llm.embedding.dims", "1024.5")]
    [InlineData("llm.embedding.base_url", "\"http://user:password@localhost/v1\"")]
    [InlineData("llm.embedding.base_url", "\"http://localhost/v1?api_key=secret\"")]
    [InlineData("llm.embedding.mode", "\"unknown\"")]
    public async Task InvalidModelParameters_AreRejectedWithoutSaving(string key, string json)
    {
        await using var db = NewDb();
        using var scope = new CqrsTestScope(db: db, isAdmin: true, baseline: Baseline());
        await Assert.ThrowsAsync<BusinessRuleException>(async () => await scope.Sender.SendAsync(new UpdateSettingsCommand(
            new Dictionary<string, JsonElement> { [key] = JsonSerializer.Deserialize<JsonElement>(json) }), Ct));
        Assert.Empty(await db.Settings.ToListAsync(Ct));
    }

    // 模型响应维度不符，任务失败且不激活。
    [Fact]
    public async Task DimensionMismatch_FailsRebuildWithoutActivation()
    {
        await using var db = NewDb();
        db.Chunks.Add(new KbChunk { Content = "text" });
        await db.SaveChangesAsync(Ct);
        using var scope = new CqrsTestScope(db: db, isAdmin: true, baseline: Baseline());
        await scope.Sender.SendAsync(new UpdateSettingsCommand(Updates(("llm.embedding.model", "wrong-dims"))), Ct);
        var worker = Worker(db, new EmbeddingFactory { Dimensions = 768 });
        await scope.Sender.SendAsync(new QueueEmbeddingRebuildCommand(), Ct);
        await worker.RunOnceAsync(Ct);
        Assert.Equal("failed", (await LatestAsync(db, Ct))!.Status);
        Assert.Equal("old-embed", (await scope.Runtime.GetLlmAsync(Ct)).EmbeddingModel);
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
