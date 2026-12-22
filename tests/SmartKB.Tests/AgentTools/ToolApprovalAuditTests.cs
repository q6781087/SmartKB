using SmartKB.AI.Tools;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.AgentTools;

/// <summary>
/// 审批审计：每一次结算只记一条，五种结局都能落到 ToolApprovalDecision。
/// 用回调收集，不依赖数据库。
/// </summary>
public class ToolApprovalAuditTests
{
    private sealed class Collector
    {
        private readonly TaskCompletionSource _first =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ToolApprovalDecision> Records { get; } = [];
        public Task First => _first.Task;

        public Task RecordAsync(ToolApprovalDecision decision)
        {
            lock (Records) Records.Add(decision);
            _first.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private static (ApprovalBroker Broker, Collector Audit) NewBroker(
        TimeSpan? timeout = null)
    {
        var audit = new Collector();
        var broker = new ApprovalBroker(timeout);
        return (broker, audit);
    }

    private static async Task<ToolApprovalDecision> WaitFirst(Collector audit)
    {
        await audit.First.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        lock (audit.Records) return audit.Records[0];
    }

    // 批准后只记录一条 approved 事件。
    [Fact]
    public async Task Approval_RecordsOneApprovedEvent()
    {
        var (broker, audit) = NewBroker();
        var request = broker.Create("u-1", "下发操作", "device_no=M-03", 42, "张三", audit.RecordAsync);
        var waiting = broker.WaitAsync(request.Id, CancellationToken.None);

        Assert.True(broker.Decide(request.Id, true, "u-1"));
        Assert.True(await waiting);
        broker.Remove(request.Id);   // 正常收尾，不应再记一条

        var record = await WaitFirst(audit);
        Assert.Equal("approved", record.Decision);
        Assert.Equal(42, record.SessionId);
        Assert.Equal("张三", record.UserName);
        Assert.Single(audit.Records);
    }

    // 拒绝后只记录一条 rejected 事件。
    [Fact]
    public async Task Rejection_RecordsOneRejectedEvent()
    {
        var (broker, audit) = NewBroker();
        var request = broker.Create("u-1", "下发操作", "摘要", audit: audit.RecordAsync);
        var waiting = broker.WaitAsync(request.Id, CancellationToken.None);

        broker.Decide(request.Id, false, "u-1");

        Assert.False(await waiting);
        Assert.Equal("rejected", (await WaitFirst(audit)).Decision);
        Assert.Single(audit.Records);
    }

    // 超时后只记录一条 timeout 事件。
    [Fact]
    public async Task Timeout_RecordsOneTimeoutEvent()
    {
        var (broker, audit) = NewBroker(TimeSpan.FromMilliseconds(40));
        var request = broker.Create("u-1", "下发操作", "摘要", audit: audit.RecordAsync);

        Assert.False(await broker.WaitAsync(request.Id, CancellationToken.None));
        broker.Remove(request.Id);

        Assert.Equal("timeout", (await WaitFirst(audit)).Decision);
        Assert.Single(audit.Records);
    }

    // 客户端断开时只记录一条 disconnected 事件。
    [Fact]
    public async Task ClientDisconnect_RecordsOneDisconnectedEvent()
    {
        var (broker, audit) = NewBroker();
        var request = broker.Create("u-1", "下发操作", "摘要", audit: audit.RecordAsync);
        using var cts = new CancellationTokenSource();
        var waiting = broker.WaitAsync(request.Id, cts.Token);
        cts.Cancel();

        Assert.False(await waiting);
        broker.Remove(request.Id);

        Assert.Equal("disconnected", (await WaitFirst(audit)).Decision);
        Assert.Single(audit.Records);
    }

    // 撤销后只记录一条 revoked 事件。
    [Fact]
    public async Task Revocation_RecordsOneRevokedEvent()
    {
        var (broker, audit) = NewBroker();
        var request = broker.Create("u-1", "下发操作", "摘要", audit: audit.RecordAsync);

        broker.Remove(request.Id);

        Assert.Equal("revoked", (await WaitFirst(audit)).Decision);
        Assert.Single(audit.Records);
    }

    // 冒领失败，不记审计。
    [Fact]
    public async Task UnauthorizedDecision_DoesNotWriteAuditEntry()
    {
        var (broker, audit) = NewBroker();
        var request = broker.Create("u-1", "下发操作", "摘要", audit: audit.RecordAsync);
        var waiting = broker.WaitAsync(request.Id, CancellationToken.None);

        Assert.False(broker.Decide(request.Id, true, "u-2"));
        Assert.True(broker.Decide(request.Id, true, "u-1"));
        await waiting;
        await Task.Delay(80, TestContext.Current.CancellationToken);
        broker.Remove(request.Id);

        Assert.Single(audit.Records);
        Assert.Equal("approved", audit.Records[0].Decision);
        Assert.Equal("u-1", audit.Records[0].UserId);
    }

    // 审计回调抛异常，不影响批准结果。
    [Fact]
    public async Task AuditCallbackFailure_PreservesApprovalResult()
    {
        var broker = new ApprovalBroker();
        var request = broker.Create(
            "u-1", "下发操作", "摘要",
            audit: _ => throw new InvalidOperationException("数据库不可用"));
        var waiting = broker.WaitAsync(request.Id, CancellationToken.None);

        Assert.True(broker.Decide(request.Id, true, "u-1"));
        Assert.True(await waiting);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        broker.Remove(request.Id);
    }

    // 审计记录只含摘要，不含密钥。
    [Fact]
    public async Task AuditEntry_ContainsSummaryWithoutSecrets()
    {
        var (broker, audit) = NewBroker();
        var request = broker.Create(
            "u-1", "下发操作", "device_no=M-03，count=2",
            audit: audit.RecordAsync);
        broker.Decide(request.Id, true, "u-1");

        var record = await WaitFirst(audit);
        Assert.Contains("M-03", record.Summary);
        Assert.DoesNotContain("apikey", record.Summary, StringComparison.OrdinalIgnoreCase);
    }
}
