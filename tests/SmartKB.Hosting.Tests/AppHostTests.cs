using System.Net;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Aspire.Hosting.ApplicationModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pgvector.EntityFrameworkCore;
using SmartKB.Application.Dtos;
using SmartKB.Domain.Entities;
using SmartKB.Domain.Enums;
using SmartKB.Hosting;
using SmartKB.Infrastructure;

namespace SmartKB.Hosting.Tests;

[CollectionDefinition("Hosting", DisableParallelization = true)]
public sealed class HostingCollection : ICollectionFixture<AppHostFixture>;

public sealed class AppHostFixture : IAsyncLifetime
{
    public const string AdminPassword = "Hosting-Test-Only-Password-2026!";
    public const string ChatApiKey = "Hosting-Test-Only-Chat-Key";
    public const string EmbeddingApiKey = "Hosting-Test-Only-Embedding-Key";
    private readonly string storage = Path.Combine(Path.GetTempPath(), "smartkb-hosting-" + Guid.NewGuid().ToString("N"));
    private IDistributedApplicationTestingBuilder? builder;
    private readonly ConcurrentQueue<string> hostLogs = new();
    public DistributedApplication App { get; private set; } = null!;
    public string? InitialEmbeddingModel { get; private set; }

    public async ValueTask InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHostMarker>(
            [
                "--Hosting:Ephemeral=true",
                "--Hosting:StoragePath=" + storage,
                "--Parameters:jwt-secret=" + new string('x', 64),
                "--Parameters:admin-password=" + AdminPassword,
                "--Parameters:chat-api-key=" + ChatApiKey,
                "--Parameters:embedding-api-key=" + EmbeddingApiKey,
                "--Parameters:postgres-password=Hosting-Test-Only-Postgres-2026",
                "--Parameters:chat-mode=Local",
                "--Parameters:chat-base-url=http://127.0.0.1:1",
                "--Parameters:embedding-model=legacy-aspire-embedding"
            ],
            (_, settings) => settings.EnvironmentName = "Development", timeout.Token);
        builder.Services.AddLogging(logging => logging.AddProvider(new FailureLogProvider(hostLogs)));
        try
        {
            App = await builder.BuildAsync(timeout.Token);
            await App.StartAsync(timeout.Token);
            await App.ResourceNotifications.WaitForResourceHealthyAsync("api", timeout.Token);
            await App.ResourceNotifications.WaitForResourceHealthyAsync("web", timeout.Token);
            await using var connection = new Npgsql.NpgsqlConnection(await App.GetConnectionStringAsync("smartkb", timeout.Token));
            await connection.OpenAsync(timeout.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"ValueJson\" FROM sys_settings WHERE \"Key\" = 'llm.embedding.model'";
            InitialEmbeddingModel = JsonSerializer.Deserialize<string>((string)(await command.ExecuteScalarAsync(timeout.Token))!);
        }
        catch (Exception exception)
        {
            var diagnostics = hostLogs.TakeLast(80).ToList();
            if (App is not null)
            {
                var logs = App.Services.GetRequiredService<ResourceLoggerService>();
                foreach (var resource in new[] { "postgres", "api", "web" })
                {
                    using var logTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await foreach (var batch in logs.WatchAsync(resource).WithCancellation(logTimeout.Token))
                        {
                            if (batch.Count == 0) continue;
                            diagnostics.AddRange(batch.TakeLast(30).Select(line => resource + ": " + line.Content));
                            break;
                        }
                    }
                    catch (OperationCanceledException) { }
                }
            }
            await DisposeAsync();
            throw new InvalidOperationException(string.Join(Environment.NewLine, diagnostics), exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (App is not null)
        {
            await App.DisposeAsync();
            App = null!;
        }
        if (builder is not null)
        {
            await builder.DisposeAsync();
            builder = null;
        }
        if (Directory.Exists(storage)) Directory.Delete(storage, recursive: true);
    }

    private sealed class FailureLogProvider(ConcurrentQueue<string> messages) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new FailureLogger(categoryName, messages);
        public void Dispose() { }

        private sealed class FailureLogger(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) messages.Enqueue(category + ": " + formatter(state, exception)
                    + (exception is null ? "" : Environment.NewLine + exception));
            }
        }
    }
}

[Collection("Hosting")]
[Trait("Category", "Hosting")]
public sealed class AppHostTests(AppHostFixture fixture)
{
    [Fact]
    public async Task 删除文档同时清理分块台账授权和物理文件()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.App.CreateHttpClient("api", "http");
        using var login = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = AppHostFixture.AdminPassword }, ct);
        login.EnsureSuccessStatusCode();
        var auth = await login.Content.ReadFromJsonAsync<LoginResponse>(ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        // EF InMemory 不支持 ExecuteDelete，在 Aspire 临时数据库中准备已完成入库的文档。
        var connection = await fixture.App.GetConnectionStringAsync("smartkb", ct);
        var options = new DbContextOptionsBuilder<SmartKbDbContext>()
            .UseNpgsql(connection, o => o.UseVector()).Options;
        await using var db = new SmartKbDbContext(options);
        var file = Path.GetTempFileName();
        try
        {
            var kb = new KnowledgeBase { Name = $"文档删除-{Guid.NewGuid():N}" };
            db.KnowledgeBases.Add(kb);
            await db.SaveChangesAsync(ct);
            var doc = new KbDocument
            {
                KbId = kb.Id, FileName = "sample.txt", FilePath = file,
                Status = DocumentStatus.Indexed, DocType = DocumentType.Txt
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync(ct);
            db.Chunks.Add(new KbChunk { KbId = kb.Id, DocumentId = doc.Id, Content = "样例" });
            db.LedgerRows.Add(new KbLedgerRow { KbId = kb.Id, SourceDocumentId = doc.Id });
            await db.SaveChangesAsync(ct);

            var path = $"/api/kbs/{kb.Id}/documents";
            var listed = await client.GetFromJsonAsync<DocumentDto[]>(path, ct);
            Assert.Equal(1, Assert.Single(listed!).ChunkCount);
            var grantsPath = $"{path}/{doc.Id}/grants";
            var grants = await client.GetFromJsonAsync<DocumentGrantsDto>(grantsPath, ct);
            var userId = grants!.AvailableUsers.First().Id;
            using var put = await client.PutAsJsonAsync(grantsPath, new SetDocumentGrantsDto([userId], []), ct);
            put.EnsureSuccessStatusCode();
            Assert.True(await db.DocumentGrants.AnyAsync(g => g.DocumentId == doc.Id, ct));
            using var response = await client.DeleteAsync($"{path}/{doc.Id}", ct);
            response.EnsureSuccessStatusCode();
            Assert.False(await db.Documents.AnyAsync(d => d.Id == doc.Id, ct));
            Assert.False(await db.DocumentGrants.AnyAsync(g => g.DocumentId == doc.Id, ct));
            Assert.False(await db.Chunks.AnyAsync(c => c.DocumentId == doc.Id, ct));
            Assert.False(await db.LedgerRows.AnyAsync(r => r.SourceDocumentId == doc.Id, ct));
            Assert.False(File.Exists(file));
            using var cleanup = await client.DeleteAsync($"/api/kbs/{kb.Id}", ct);
            cleanup.EnsureSuccessStatusCode();
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task 数据库初始化成功且模型不可用时仍保持就绪()
    {
        using var client = fixture.App.CreateHttpClient("api", "http");
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("Healthy", await client.GetStringAsync("/alive", ct));
        using var ready = await client.GetAsync("/health/ready", ct);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var report = await client.GetFromJsonAsync<JsonDocument>("/health", ct);
        Assert.Equal("degraded", report!.RootElement.GetProperty("status").GetString());
        var checks = report.RootElement.GetProperty("checks").EnumerateArray().ToArray();
        foreach (var name in new[] { "database", "pgvector", "storage" })
            Assert.Contains(checks, check => check.GetProperty("name").GetString() == name
                && check.GetProperty("status").GetString() == "healthy");
    }

    [Fact]
    public async Task 前端可访问且代理登录与SignalR协商成功()
    {
        using var client = fixture.App.CreateHttpClient("web", "http");
        var ct = TestContext.Current.CancellationToken;
        Assert.Contains("<div id=\"app\"></div>", await client.GetStringAsync("/", ct));
        using var login = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = AppHostFixture.AdminPassword }, ct);
        login.EnsureSuccessStatusCode();
        using var payload = await login.Content.ReadFromJsonAsync<JsonDocument>(ct);
        var token = payload!.RootElement.GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var me = await client.GetAsync("/api/auth/me", ct);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        using var negotiate = await client.PostAsync("/hubs/chat/negotiate?negotiateVersion=1", null, ct);
        negotiate.EnsureSuccessStatusCode();
        using var connection = await negotiate.Content.ReadFromJsonAsync<JsonDocument>(ct);
        var connectionToken = connection!.RootElement.GetProperty("connectionToken").GetString();
        Assert.False(string.IsNullOrEmpty(connectionToken));

        // Verify the actual WebSocket upgrade through Vite, without making a model request.
        using var socketTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        socketTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        var endpoint = new UriBuilder(client.BaseAddress!)
        {
            Scheme = client.BaseAddress!.Scheme == "https" ? "wss" : "ws",
            Path = "/hubs/chat",
            Query = "id=" + Uri.EscapeDataString(connectionToken!) + "&access_token=" + Uri.EscapeDataString(token!)
        };
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(endpoint.Uri, socketTimeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e").AsMemory(),
            WebSocketMessageType.Text, true, socketTimeout.Token);
        var buffer = new byte[1024];
        var received = await socket.ReceiveAsync(buffer.AsMemory(), socketTimeout.Token);
        Assert.Contains("{}\u001e", Encoding.UTF8.GetString(buffer, 0, received.Count));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Test completed", socketTimeout.Token);
    }
}
