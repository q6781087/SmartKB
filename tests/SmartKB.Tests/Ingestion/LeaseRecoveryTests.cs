using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SmartKB.AI.Ingestion;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Infrastructure.Persistence;
using Xunit;

namespace SmartKB.Tests.Ingestion;

/// <summary>
/// 崩溃恢复的并发语义测试。
/// 现状缺陷（复现于本次改动前）：恢复 SQL 无条件把所有 Parsing 打回 Uploaded，
/// 且只在启动时执行一次——任一实例重启都会误伤其他实例正在解析的文档，
/// 而崩溃后若没有实例重启，僵尸文档无法自愈。
/// 修复后由「租约 + 周期恢复」取代，以下用例锁定其 SQL 与调度语义。
/// </summary>
public class LeaseRecoveryTests
{
    [Fact(DisplayName = "恢复 SQL 只归还租约过期的 Parsing，绝不无条件重置")]
    public void RecoverSql_OnlyResetsExpiredLease()
    {
        var sql = QueueSql.RecoverStaleParsing;
        Assert.Contains("LeaseExpiresAt", sql);
        Assert.Contains("NOW()", sql);
        Assert.Contains("IS NULL OR", sql);
        Assert.DoesNotContain("WHERE \"Status\" = 1;", sql);
    }

    [Fact(DisplayName = "认领 SQL 原子写入租约，且使用 FOR UPDATE SKIP LOCKED")]
    public void ClaimSql_WritesLeaseAtomically()
    {
        var sql = QueueSql.ClaimNext;
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.Contains("LeaseOwner", sql);
        Assert.Contains("LeaseExpiresAt", sql);
        Assert.Contains("NOW()", sql);
        Assert.Contains("@owner", sql);
    }

    [Fact(DisplayName = "续租与释放都带 owner 条件，租约易主后无法再续或误清")]
    public void RenewAndReleaseSql_AreOwnerGuarded()
    {
        Assert.Contains("\"Status\" = 1 AND \"LeaseOwner\" = @owner", QueueSql.RenewLease);
        Assert.Contains("\"LeaseOwner\" = @owner", QueueSql.ReleaseLease);
    }

    [Fact(DisplayName = "租约参数默认值与钳制区间")]
    public void LeaseOptions_DefaultsAndClamp()
    {
        var defaults = new ConfigurationBuilder().Build().ResolveIngestionLease();
        Assert.Equal(600, defaults.LeaseSeconds);
        Assert.Equal(30, defaults.RecoveryIntervalSeconds);
        Assert.Equal(TimeSpan.FromSeconds(200), defaults.RenewInterval);

        var clamped = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartKB:IngestionLease:LeaseSeconds"] = "1",
            ["SmartKB:IngestionLease:RecoveryIntervalSeconds"] = "99999"
        }).Build().ResolveIngestionLease();
        Assert.Equal(IngestionLeaseOptions.LeaseSecondsMin, clamped.LeaseSeconds);
        Assert.Equal(IngestionLeaseOptions.RecoveryIntervalSecondsMax, clamped.RecoveryIntervalSeconds);
    }

    [Fact(DisplayName = "Database 模式周期性恢复，不止启动时执行一次")]
    public async Task Host_RecoversPeriodically_NotOnlyAtStartup()
    {
        var store = new CountingQueueStore();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartKB:QueueMode"] = "Database",
            ["SmartKB:IngestionLease:LeaseSeconds"] = "30",
            ["SmartKB:IngestionLease:RecoveryIntervalSeconds"] = "5"
        }).Build();

        var host = new DocumentProcessingHost(
            new DocumentQueue(),
            new FakeScopeFactory(store),
            config,
            NullLogger<DocumentProcessingHost>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await host.StartAsync(cts.Token);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(7), CancellationToken.None);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        // 首次循环立即扫描一次；7 秒内按 5 秒间隔应至少再扫一次
        Assert.True(store.RecoverCalls >= 2, $"恢复仅执行了 {store.RecoverCalls} 次，退化为只在启动时跑一次");
        Assert.True(store.ClaimCalls > 0);
    }

    private sealed class CountingQueueStore : StubDocumentQueueStore
    {
        public int RecoverCalls;
        public int ClaimCalls;

        public CountingQueueStore() : base(new NoopStore()) { }

        public override bool IsRelational => true;

        public override Task<int> RecoverStaleParsingAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref RecoverCalls);
            return Task.FromResult(0);
        }

        public override Task<long?> ClaimNextAsync(
            string owner, int leaseSeconds, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ClaimCalls);
            return Task.FromResult<long?>(null);
        }
    }

    private sealed class NoopStore : IIngestionStore
    {
        public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(0);
        public void ClearChangeTracker() { }
        public Task<ITransactionScope?> BeginTransactionAsync(CancellationToken ct = default) =>
            Task.FromResult<ITransactionScope?>(null);
        public Task<IAsyncDisposable> AcquireModelLockAsync(bool exclusive = false, CancellationToken ct = default) =>
            Task.FromResult<IAsyncDisposable>(NoopDisposable.Instance);
        public Task<KbDocument?> FindWithKnowledgeBaseAsync(
            long documentId, CancellationToken ct = default) => Task.FromResult<KbDocument?>(null);
        public Task PurgeDerivedAsync(long documentId, CancellationToken ct = default) => Task.CompletedTask;
        public void AddChunks(IEnumerable<KbChunk> chunks) { }
        public void AddLedgerRows(IEnumerable<KbLedgerRow> rows) { }
        public Task<bool> RemoveReplacedDocumentAsync(long documentId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> RestoreReplacedDocumentAsync(long documentId, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class NoopDisposable : IAsyncDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeScopeFactory(IDocumentQueueStore store) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(store);

        private sealed class Scope(IDocumentQueueStore store) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new ScopeProvider(store);
            public void Dispose() { }
        }

        private sealed class ScopeProvider(IDocumentQueueStore store) : IServiceProvider
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(IDocumentQueueStore) ? store : null;
        }
    }
}
