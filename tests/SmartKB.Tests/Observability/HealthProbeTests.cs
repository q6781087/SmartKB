using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using SmartKB.Abstractions.Configuration;
using SmartKB.Api.Health;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.Observability;

/// <summary>
/// 健康检查分级与脱敏：DB/存储故障 → unhealthy，LLM 抖动 → degraded（不误杀容器），
/// 非关系型 provider → skipped；ApiKey 绝不出现在响应 Detail 里。
/// </summary>
public class HealthProbeTests
{
    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("模拟网络不可达"));
    }

    private sealed class FakeFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static IConfiguration Config(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value))
            .Build();

    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), "smartkb-health-" + Guid.NewGuid().ToString("N"));

    private static HealthProbe NewProbe(
        SmartKbDbContext db, IConfiguration config, HttpClient? client = null,
        HealthCheckCache? cache = null, ILlmSettingsProvider? llmSettings = null) =>
        new(new DbHealthProbe(db), config, new FakeFactory(client ?? new HttpClient(new NoNetworkHandler())),
            cache ?? new HealthCheckCache(), NullLogger<HealthProbe>.Instance, llmSettings);

    // 运行时模型配置读取与数据库探活不并发使用同一上下文。
    [Fact]
    public async Task HealthChecks_AvoidConcurrentDbContextUseForSettingsAndDatabase()
    {
        var options = new DbContextOptionsBuilder<SmartKbDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new SlowConnectContext(options);
        var provider = new ConcurrentAccessProvider(db);
        var dir = TempDir();
        try
        {
            var report = await NewProbe(db,
                Config(("SmartKB:FileStoragePath", dir)), llmSettings: provider)
                .CheckAsync(TestContext.Current.CancellationToken);
            Assert.False(provider.ObservedConcurrentAccess);
            Assert.Equal("healthy", report.Checks.Single(c => c.Name == "database").Status);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // 数据库与运行时配置不可用时仍返回完整报告且不泄露异常内容。
    [Fact]
    public async Task UnavailableDatabaseAndSettings_ReturnFullReportWithoutExceptionDetails()
    {
        using var db = TestDb.Create();
        db.Dispose();
        var dir = TempDir();
        try
        {
            var report = await NewProbe(db, Config(("SmartKB:FileStoragePath", dir)),
                llmSettings: new UnavailableSettingsProvider()).CheckAsync(TestContext.Current.CancellationToken);
            Assert.Equal("unhealthy", report.Status);
            Assert.Equal(4, report.Checks.Count);
            Assert.Equal("degraded", report.Checks.Single(c => c.Name == "llm").Status);
            Assert.All(report.Checks, c => Assert.DoesNotContain("secret-value", c.Detail ?? ""));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class SlowConnectContext(DbContextOptions<SmartKbDbContext> options) : SmartKbDbContext(options)
    {
        public bool Connecting { get; set; }
        public override DatabaseFacade Database => new SlowConnectFacade(this);

        private sealed class SlowConnectFacade(SlowConnectContext context) : DatabaseFacade(context)
        {
            public override async Task<bool> CanConnectAsync(CancellationToken cancellationToken = default)
            {
                context.Connecting = true;
                try
                {
                    await Task.Delay(50, cancellationToken);
                    return true;
                }
                finally { context.Connecting = false; }
            }
        }
    }

    private sealed class ConcurrentAccessProvider(SlowConnectContext db) : ILlmSettingsProvider
    {
        public bool ObservedConcurrentAccess { get; private set; }
        public Task<LlmRuntimeSettings> GetAsync(CancellationToken ct = default)
        {
            ObservedConcurrentAccess = db.Connecting;
            return Task.FromResult(LlmRuntimeSettings.Empty);
        }
    }

    private sealed class UnavailableSettingsProvider : ILlmSettingsProvider
    {
        public Task<LlmRuntimeSettings> GetAsync(CancellationToken ct = default) =>
            Task.FromException<LlmRuntimeSettings>(new InvalidOperationException("secret-value"));
    }

    // 内存 Provider 与未配置 ApiKey，整体 degraded，四项检查齐全。
    [Fact]
    public async Task InMemoryDatabaseAndMissingKey_ReturnDegradedWithAllFourChecks()
    {
        using var db = TestDb.Create();
        var dir = TempDir();
        try
        {
            var config = Config(
                ("Llm:Chat:Mode", "Online"),
                ("Llm:Chat:BaseUrl", "https://example.invalid/v1"),
                ("Llm:Chat:ApiKey", ""),
                ("SmartKB:FileStoragePath", dir));

            var report = await NewProbe(db, config).CheckAsync(TestContext.Current.CancellationToken);

            Assert.Equal("degraded", report.Status);
            Assert.Equal("ok", report.Db); // 兼容旧版 { status, db } 字段
            Assert.Equal(4, report.Checks.Count);
            Assert.Contains(report.Checks, c => c.Name == "database" && c.Status == "healthy");
            Assert.Contains(report.Checks, c => c.Name == "storage" && c.Status == "healthy");
            Assert.Contains(report.Checks, c => c.Name == "pgvector" && c.Status == "skipped");
            Assert.Contains(report.Checks, c => c.Name == "llm" && c.Status == "degraded");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // LLM 端点不可达时返回 degraded，不回显密钥。
    [Fact]
    public async Task UnreachableModel_DegradesWithoutExposingKey()
    {
        using var db = TestDb.Create();
        var dir = TempDir();
        try
        {
            var config = Config(
                ("Llm:Chat:Mode", "Online"),
                ("Llm:Chat:BaseUrl", "https://example.invalid/v1"),
                ("Llm:Chat:ApiKey", "SuperSecret-Key"),
                ("SmartKB:FileStoragePath", dir));

            var report = await NewProbe(db, config, new HttpClient(new NoNetworkHandler())).CheckAsync(TestContext.Current.CancellationToken);

            Assert.Equal("degraded", report.Status); // 不是 unhealthy，避免编排器重启容器
            Assert.Equal("degraded", report.Checks.Single(c => c.Name == "llm").Status);
            var details = string.Join("|", report.Checks.Select(c => c.Detail ?? ""));
            Assert.DoesNotContain("SuperSecret-Key", details);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // 数据库不可用，判为 unhealthy 且 db 字段为 error。
    [Fact]
    public async Task UnavailableDatabase_ReturnsUnhealthyWithDatabaseError()
    {
        var db = TestDb.Create();
        var dir = TempDir();
        try
        {
            db.Dispose(); // CanConnectAsync 抛异常

            var config = Config(
                ("Llm:Chat:Mode", "Online"),
                ("Llm:Chat:ApiKey", ""),
                ("SmartKB:FileStoragePath", dir));

            var report = await NewProbe(db, config).CheckAsync(TestContext.Current.CancellationToken);

            Assert.Equal("unhealthy", report.Status);
            Assert.Equal("error", report.Db);
            Assert.Equal("unhealthy", report.Checks.Single(c => c.Name == "database").Status);
            Assert.Equal("skipped", report.Checks.Single(c => c.Name == "pgvector").Status);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // 缓存命中时，不重复探测外部 LLM 端点。
    [Fact]
    public async Task CachedReport_SkipsRepeatedModelProbe()
    {
        using var db = TestDb.Create();
        var dir = TempDir();
        try
        {
            var handler = new CountingHandler();
            var config = Config(
                ("Llm:Chat:Mode", "Online"),
                ("Llm:Chat:BaseUrl", "https://example.invalid/v1"),
                ("Llm:Chat:ApiKey", "key"),
                ("SmartKB:FileStoragePath", dir));
            var probe = NewProbe(db, config, new HttpClient(handler), new HealthCheckCache());

            var first = await probe.CheckAsync(TestContext.Current.CancellationToken);
            var second = await probe.CheckAsync(TestContext.Current.CancellationToken);

            Assert.Same(first, second);
            Assert.Equal(2, handler.Calls); // 首次探测 Chat + Embedding 各一次，缓存命中后不再探测
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
