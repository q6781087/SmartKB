using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pgvector.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Infrastructure;
using SmartKB.Abstractions.Configuration;
using SmartKB.DbMigrator;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SmartKB.Abstractions.Domain.Enums;

namespace SmartKB.Hosting.Tests;

[Collection("Hosting")]
[Trait("Category", "Hosting")]
public class ModelManagementHostingTests(AppHostFixture fixture)
{
    // 旧库升级补齐模型配置，保留页面值与已有向量，重复启动不覆盖。
    [Fact]
    public async Task ModelUpgrade_FillsMissingSettingsAndPreservesExistingValuesAndVectors()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await fixture.App.GetConnectionStringAsync("smartkb", ct);
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync(ct);
        var databaseName = "smartkb_model_upgrade_" + Guid.NewGuid().ToString("N");
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE DATABASE {databaseName}";
        await command.ExecuteNonQueryAsync(ct);
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(connectionString) { Database = databaseName, Pooling = false };
            var options = DatabaseMigrator.Options(connection.ConnectionString);
            await using var db = new SmartKbDbContext(options);
            await db.GetService<IMigrator>().MigrateAsync("20261202205000_AddToolApprovalLogs", ct);
            await db.Database.OpenConnectionAsync(ct);
            try { await ((NpgsqlConnection)db.Database.GetDbConnection()).ReloadTypesAsync(ct); }
            finally { await db.Database.CloseConnectionAsync(); }
            // 仅按 AddToolApprovalLogs 当时的表结构写入，避免当前 EF 模型引用尚未迁移的列。
            const long kbId = 41, documentId = 42, chunkId = 43;
            const string metadata = "{}";
            const string chatModel = "\"page-chat\"";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO kb_knowledge_bases ("Id", "Name", "FieldSchemaJson", "EnableLedger", "CreatedAt")
                VALUES ({kbId}, '升级前知识库', '[]', true, now());
                INSERT INTO kb_documents ("Id", "KbId", "KnowledgeBaseId", "FileName", "FilePath",
                                          "DocType", "Status", "MetadataJson", "UploadedBy", "CreatedAt")
                VALUES ({documentId}, {kbId}, {kbId}, 'old.txt', 'old.txt', 0, 2, {metadata}, 1, now());
                INSERT INTO kb_chunks ("Id", "KbId", "DocumentId", "Seq", "Content", "TokenCount", "MetadataJson", "Embedding")
                VALUES ({chunkId}, {kbId}, {documentId}, 0, '升级前的原文', 1, {metadata}, array_fill(0.1::real, ARRAY[1024])::vector);
                INSERT INTO sys_settings ("Key", "ValueJson", "UpdatedAt")
                VALUES ('llm.chat.model', {chatModel}, now());
                """, ct);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = connection.ConnectionString,
                ["Llm:Embedding:EmbeddingModel"] = "before-upgrade",
                ["Llm:Embedding:ApiKey"] = "not-persisted"
            }).Build();
            var migration = new DatabaseMigrator(config, NullLogger<DatabaseMigrator>.Instance);
            // 缺少初始密码时失败，不得留下部分种子。修正配置后允许两个迁移进程同时重试。
            await Assert.ThrowsAsync<InvalidOperationException>(() => migration.RunAsync(ct));
            Assert.False(await db.Roles.AnyAsync(ct));
            config["SmartKB:AdminInitialPassword"] = AppHostFixture.AdminPassword;
            await Task.WhenAll(migration.RunAsync(ct), migration.RunAsync(ct));
            var adminUser = await db.Users.SingleAsync(ct);
            var originalHash = adminUser.PasswordHash;
            Assert.Equal(3, await db.Roles.CountAsync(ct));
            Assert.True(adminUser.IsAdmin);
            adminUser.IsAdmin = false;
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            config["Llm:Embedding:EmbeddingModel"] = "changed-deployment-default";
            config["SmartKB:AdminInitialPassword"] = Guid.NewGuid().ToString();
            await migration.RunAsync(ct);
            var repaired = await db.Users.SingleAsync(ct);
            Assert.True(repaired.IsAdmin);
            Assert.Equal(originalHash, repaired.PasswordHash);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
            Assert.Equal("\"page-chat\"", (await db.Settings.FindAsync(["llm.chat.model"], ct))!.ValueJson);
            Assert.Equal("\"before-upgrade\"", (await db.Settings.FindAsync(["llm.embedding.model"], ct))!.ValueJson);
            var document = await db.Documents.AsNoTracking().SingleAsync(ct);
            Assert.Equal(documentId, document.Id);
            Assert.Equal("old.txt", document.FileName);
            Assert.Null(document.ReplacesDocumentId);
            var preserved = await db.Chunks.AsNoTracking().SingleAsync(ct);
            Assert.Equal(chunkId, preserved.Id);
            Assert.Equal(document.Id, preserved.DocumentId);
            Assert.Equal("升级前的原文", preserved.Content);
            Assert.Equal(1024, preserved.Embedding!.Length);
            Assert.All(preserved.Embedding, value => Assert.Equal(0.1f, value));
            Assert.False(await db.Settings.AnyAsync(s => s.ValueJson.Contains("not-persisted"), ct));
        }
        finally
        {
            // 仅清理本测试在 Aspire 临时容器中创建的随机数据库。
            command.CommandText = $"DROP DATABASE {databaseName} WITH (FORCE)";
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    // 首次启动导入旧模型参数，后续不再暴露这七个参数，访问模型接口需要登录。
    [Fact]
    public async Task ModelParameters_ImportLegacyValuesOnceAndRequireAuthenticatedAccess()
    {
        var model = fixture.App.Services.GetRequiredService<DistributedApplicationModel>();
        var parameters = model.Resources.OfType<ParameterResource>().Select(r => r.Name).ToArray();
        foreach (var name in new[] { "chat-mode", "chat-base-url", "chat-model", "embedding-mode",
                     "embedding-base-url", "embedding-model", "embedding-dims" })
            Assert.DoesNotContain(name, parameters);
        Assert.Contains("chat-api-key", parameters);
        Assert.Contains("embedding-api-key", parameters);
        Assert.Equal("legacy-aspire-embedding", fixture.InitialEmbeddingModel);
        using var client = fixture.App.CreateHttpClient("api", "http");
        var ct = TestContext.Current.CancellationToken;
        using var unauthorized = await client.PostAsJsonAsync("/api/settings/models/test",
            new { kind = "embedding", mode = "Local", baseUrl = "http://localhost:1/v1", model = "test" }, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        var options = await DbOptions(ct);
        await using var db = new SmartKbDbContext(options);
        // 此值只通过已移除资源的旧 Parameters:* 输入，证明升级桥接生效。
        var imported = await db.Settings.SingleAsync(s => s.Key == "system.model-configuration-migrated-v1", ct);
        Assert.Equal("true", imported.ValueJson);
        Assert.False(await db.Settings.AnyAsync(s => s.Key.Contains("api_key"), ct));
    }

    // 在 PostgreSQL 上验证重建失败时保留旧向量，重试后原子切换并保留引用与授权。
    [Fact]
    public async Task EmbeddingRebuild_PreservesVectorsOnFailureAndSwitchesAtomicallyOnRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        var mockBuilder = WebApplication.CreateSlimBuilder();
        mockBuilder.Logging.ClearProviders();
        mockBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var mock = mockBuilder.Build();
        var calls = 0;
        var fail = true;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.MapPost("/v1/embeddings", async (HttpContext context) =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var name = body.RootElement.GetProperty("model").GetString();
            if (name == "new-model")
            {
                var call = Interlocked.Increment(ref calls);
                if (call == 1)
                {
                    arrived.TrySetResult();
                    await release.Task.WaitAsync(context.RequestAborted);
                }
                if (call == 2 && fail) return Results.BadRequest(new { message = "synthetic failure" });
            }
            var count = body.RootElement.GetProperty("input").GetArrayLength();
            return Results.Json(new { data = Enumerable.Range(0, count).Select(i => new
            {
                index = i, embedding = Enumerable.Range(0, 1024).Select(d =>
                    d == (name == "new-model" ? 1 : 0) ? 1f : 0f).ToArray()
            }) });
        });
        await mock.StartAsync(ct);
        using var client = fixture.App.CreateHttpClient("api", "http");
        using var login = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = AppHostFixture.AdminPassword }, ct);
        login.EnsureSuccessStatusCode();
        using var payload = await login.Content.ReadFromJsonAsync<JsonDocument>(ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            payload!.RootElement.GetProperty("token").GetString());
        await Save(client, new Dictionary<string, object>
        {
            ["llm.embedding.mode"] = "Local", ["llm.embedding.base_url"] = mock.Urls.Single() + "/v1",
            ["llm.embedding.model"] = "old-model"
        }, ct);
        var options = await DbOptions(ct);
        await using var db = new SmartKbDbContext(options);
        var kb = new KnowledgeBase { Name = "模型切换集成测试" };
        var document = new KbDocument { KnowledgeBase = kb, FileName = "sample.txt", Status = DocumentStatus.Indexed, DocType = DocumentType.Txt };
        db.Documents.Add(document);
        await db.SaveChangesAsync(ct);
        for (var i = 0; i < 34; i++)
            db.Chunks.Add(new KbChunk { KbId = kb.Id, DocumentId = document.Id, Seq = i,
                Content = "分块" + i, Embedding = Enumerable.Range(0, 1024).Select(d => d == 0 ? 1f : 0f).ToArray() });
        db.DocumentGrants.Add(new KbDocumentGrant { DocumentId = document.Id, UserId = 1 });
        await db.SaveChangesAsync(ct);
        var originalIds = await db.Chunks.OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(ct);
        using var tested = await client.PostAsJsonAsync("/api/settings/models/test", new
        {
            kind = "embedding", mode = "Local", baseUrl = mock.Urls.Single() + "/v1", model = "old-model", dimensions = 1024
        }, ct);
        tested.EnsureSuccessStatusCode();
        using var testResult = await tested.Content.ReadFromJsonAsync<JsonDocument>(ct);
        Assert.True(testResult!.RootElement.GetProperty("success").GetBoolean());
        await Save(client, new Dictionary<string, object> { ["llm.embedding.model"] = "new-model" }, ct);
        using var queued = await client.PostAsync("/api/settings/models/rebuild", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        try
        {
            // 与真实查询相同的共享锁：后台暂存/切换必须等待，不可跨越在途查询。
            await using var readerDb = new SmartKbDbContext(options);
            await using (await EmbeddingModelLock.AcquireAsync(readerDb, ct: ct))
            {
                release.TrySetResult();
                using var current = await client.GetFromJsonAsync<JsonDocument>("/api/settings", ct);
                Assert.Equal("old-model", current!.RootElement.GetProperty("llm").GetProperty("embeddingModel").GetString());
                var old = await readerDb.Chunks.AsNoTracking().FirstAsync(ct);
                Assert.Equal(1f, old.Embedding![0]);
            }
            await WaitStatus(client, "failed", ct);
            Assert.Equal(32, await db.EmbeddingRebuildVectors.CountAsync(ct));
            Assert.All(await db.Chunks.AsNoTracking().ToListAsync(ct), c => Assert.Equal(1f, c.Embedding![0]));
            fail = false;
            using var retried = await client.PostAsync("/api/settings/models/rebuild", null, ct);
            retried.EnsureSuccessStatusCode();
            await WaitStatus(client, "completed", ct);
            Assert.Equal(3, calls); // 已完成的 32 块未重复请求。
            Assert.Equal(originalIds, await db.Chunks.OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(ct));
            Assert.All(await db.Chunks.AsNoTracking().ToListAsync(ct), c =>
            {
                Assert.Equal(0f, c.Embedding![0]);
                Assert.Equal(1f, c.Embedding![1]);
            });
            Assert.True(await db.DocumentGrants.AnyAsync(g => g.DocumentId == document.Id && g.UserId == 1, ct));
            Assert.Empty(await db.EmbeddingRebuildVectors.ToListAsync(ct));
            using var applied = await client.GetFromJsonAsync<JsonDocument>("/api/settings", ct);
            Assert.Equal("new-model", applied!.RootElement.GetProperty("llm").GetProperty("embeddingModel").GetString());

            // 用刚切换完成的真实索引和本地模拟的向量服务验证评测闭环。
            await VerifyEvaluationAsync(client, kb.Id, document.Id, ct);
        }
        finally { release.TrySetResult(); }
        // 测试容器与数据库由 Aspire fixture 销毁，不接触本机开发卷。
    }

    private static async Task VerifyEvaluationAsync(HttpClient client, long kbId, long docId, CancellationToken ct)
    {
        const string cases = "/api/eval/cases";
        const string runs = "/api/eval/runs";
        using var invalid = await client.PostAsJsonAsync(cases, new { knowledgeBaseId = kbId, question = "q" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var create = await client.PostAsJsonAsync(cases, new
        {
            knowledgeBaseId = kbId, question = "题目", expectedDocIds = new[] { docId, docId }
        }, ct);
        create.EnsureSuccessStatusCode();
        using var saved = await create.Content.ReadFromJsonAsync<JsonDocument>(ct);
        var id = saved!.RootElement.GetProperty("id").GetInt64();
        using var update = await client.PostAsJsonAsync(cases, new
        {
            id, knowledgeBaseId = kbId, question = " 分块 ", expectedDocIds = new[] { docId, docId }
        }, ct);
        update.EnsureSuccessStatusCode();
        var items = await client.GetFromJsonAsync<JsonElement[]>($"{cases}?kbId={kbId}", ct);
        var item = Assert.Single(items!);
        Assert.Equal("分块", item.GetProperty("question").GetString());
        Assert.Equal(1, item.GetProperty("expectedDocIds").GetArrayLength());

        using var run = await client.PostAsJsonAsync(runs, new { caseIds = new[] { id } }, ct);
        run.EnsureSuccessStatusCode();
        using var result = await run.Content.ReadFromJsonAsync<JsonDocument>(ct);
        Assert.Equal(1, result!.RootElement.GetProperty("caseCount").GetInt32());
        Assert.Equal(1d, result.RootElement.GetProperty("hitRate").GetDouble());
        Assert.Equal(1d, result.RootElement.GetProperty("mrr").GetDouble());
        using var history = await client.GetFromJsonAsync<JsonDocument>(runs + "?page=1&pageSize=1", ct);
        var latest = history!.RootElement.GetProperty("items")[0];
        Assert.Equal(result.RootElement.GetProperty("id").GetInt64(), latest.GetProperty("id").GetInt64());
        var detail = latest.GetProperty("details")[0];
        Assert.Equal(id, detail.GetProperty("caseId").GetInt64());
        Assert.True(detail.GetProperty("hit").GetBoolean());
        Assert.Equal(docId, detail.GetProperty("hitDocId").GetInt64());

        using var deleted = await client.DeleteAsync($"{cases}/{id}", ct);
        deleted.EnsureSuccessStatusCode();
        using var missing = await client.DeleteAsync($"{cases}/{id}", ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private async Task<DbContextOptions<SmartKbDbContext>> DbOptions(CancellationToken ct)
    {
        var connection = await fixture.App.GetConnectionStringAsync("smartkb", ct);
        return new DbContextOptionsBuilder<SmartKbDbContext>().UseNpgsql(connection, o => o.UseVector()).Options;
    }

    private static async Task Save(HttpClient client, Dictionary<string, object> values, CancellationToken ct)
    {
        using var response = await client.PutAsJsonAsync("/api/settings", values, ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task WaitStatus(HttpClient client, string status, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        while (true)
        {
            using var result = await client.GetFromJsonAsync<JsonDocument>("/api/settings", timeout.Token);
            if (result!.RootElement.GetProperty("embeddingRebuild").GetProperty("status").GetString() == status) return;
            await Task.Delay(100, timeout.Token);
        }
    }
}
