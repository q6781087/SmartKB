using System.Collections.Concurrent;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.AI.Tools;

/// <summary>推给前端的审批请求；只含展示所需信息，不含密钥</summary>
public sealed record ToolApprovalRequest(
    string Id, string UserId, string ToolName, string Summary);

/// <summary>
/// 审批决定（已落库语义）。Decision 取值为 approved / rejected / timeout / disconnected / revoked。
/// 这是 AI 层与审计层之间的契约：AI 层只产出决定，不碰数据库。
/// </summary>
public sealed record ToolApprovalDecision(
    string RequestId, string UserId, string ToolName, string Summary,
    string Decision, long? SessionId = null, string? UserName = null);

/// <summary>
/// 工具调用前的审批门。问答链路传入基于 SignalR 的实现，由用户决定是否执行；
/// 单元测试用 AutoApprovalGate 直接放行。没有审批门的链路（网关），
/// 需要确认的工具在 ConfiguredHttpToolFunction 里直接拒绝，不会静默放行。
/// </summary>
public interface IToolApprovalGate
{
    Task<bool> RequestAsync(string toolName, string summary, CancellationToken ct = default);
}

public sealed class AutoApprovalGate : IToolApprovalGate
{
    public static readonly AutoApprovalGate Instance = new();

    public Task<bool> RequestAsync(string toolName, string summary, CancellationToken ct = default) =>
        Task.FromResult(true);
}

/// <summary>
/// 单例：保存"待审批"与"等待结果的调用方"之间的对应关系。
/// 不引用 SignalR 或其他 Web 类型——推送由调用方（Hub）通过回调完成。
/// 超时、客户端断开、请求被冒领，全部按"拒绝"处理，绝不因为审批环节而真的执行工具。
///
/// 每一次结算（批准 / 拒绝 / 超时 / 断开 / 撤销）只会触发一次审计回调；
/// 回调只负责写审计，写不进去也不影响审批结果和工具是否执行。
/// </summary>
public sealed class ApprovalBroker
{
    private sealed class Pending(
        string userId, string toolName, string summary, long? sessionId, string? userName,
        Func<ToolApprovalDecision, Task>? audit, CancellationTokenSource timeout)
    {
        public string UserId { get; } = userId;
        public string ToolName { get; } = toolName;
        public string Summary { get; } = summary;
        public long? SessionId { get; } = sessionId;
        public string? UserName { get; } = userName;
        public Func<ToolApprovalDecision, Task>? Audit { get; } = audit;
        public CancellationTokenSource Timeout { get; } = timeout;
        public TaskCompletionSource<bool> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Settled;
        public int Audited;
    }

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly TimeSpan _timeout;

    public ApprovalBroker(TimeSpan? timeout = null) =>
        _timeout = timeout ?? TimeSpan.FromSeconds(90);

    public ToolApprovalRequest Create(
        string userId, string toolName, string summary,
        long? sessionId = null, string? userName = null,
        Func<ToolApprovalDecision, Task>? audit = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var timeout = new CancellationTokenSource(_timeout);
        var pending = new Pending(userId, toolName, summary, sessionId, userName, audit, timeout);
        _pending[id] = pending;
        // 超时按拒绝处理。不自动执行工具——宁可让用户再问一次。
        timeout.Token.Register(() => Settle(id, "timeout", false));
        return new ToolApprovalRequest(id, userId, toolName, summary);
    }

    public async Task<bool> WaitAsync(string id, CancellationToken ct)
    {
        if (!_pending.TryGetValue(id, out var pending)) return false;
        // 客户端断开也按拒绝处理
        using var reg = ct.Register(() => Settle(id, "disconnected", false));
        return await pending.Tcs.Task;
    }

    /// <summary>用户决定；请求不属于该用户时返回 false（防止冒领别人的审批）</summary>
    public bool Decide(string id, bool approved, string userId)
    {
        if (!_pending.TryGetValue(id, out var pending)) return false;
        if (!string.Equals(pending.UserId, userId, StringComparison.Ordinal)) return false;
        if (!SettleCore(pending, approved)) return false;
        pending.Timeout.Cancel();
        WriteAudit(pending, approved ? "approved" : "rejected", id);
        return true;
    }

    public void Remove(string id)
    {
        if (!_pending.TryRemove(id, out var pending)) return;
        // 请求被撤销时立刻唤醒等待方，避免一直挂到超时
        if (SettleCore(pending, false))
            WriteAudit(pending, "revoked", id);
        pending.Timeout.Cancel();
        pending.Timeout.Dispose();
    }

    private void Settle(string id, string decision, bool approved)
    {
        if (!_pending.TryGetValue(id, out var pending)) return;
        if (!SettleCore(pending, approved)) return;   // 已有决定，不重复结算
        WriteAudit(pending, decision, id);
    }

    private static bool SettleCore(Pending pending, bool approved)
    {
        if (Interlocked.Exchange(ref pending.Settled, 1) != 0) return false;
        pending.Tcs.TrySetResult(approved);
        return true;
    }

    /// <summary>
    /// 落库是"副作用中的副作用"：决定已经完成，审计在后台写，且任何异常都吞掉。
    /// 绝不因为审计写不进去就让审批失败——那会导致工具被调用却没有审批记录。
    /// 用 Interlocked 保证一个请求只记一条，和结算路径无关。
    /// </summary>
    private static void WriteAudit(Pending pending, string decision, string requestId)
    {
        var audit = pending.Audit;
        if (audit is null || Interlocked.Exchange(ref pending.Audited, 1) != 0) return;
        var record = new ToolApprovalDecision(
            requestId, pending.UserId, pending.ToolName, pending.Summary,
            decision, pending.SessionId, pending.UserName);
        _ = Task.Run(async () =>
        {
            try { await audit(record); }
            catch { /* 审计失败不影响业务，宿主另有日志 */ }
        });
    }
}

/// <summary>一次问答的审批门：创建请求 → 通知前端 → 等用户决定</summary>
public sealed class ApprovalGate(
    ApprovalBroker broker,
    string userId,
    Func<ToolApprovalRequest, Task> notify,
    long? sessionId = null,
    string? userName = null,
    Func<ToolApprovalDecision, Task>? audit = null) : IToolApprovalGate
{
    private readonly ConcurrentBag<string> _issued = [];

    public async Task<bool> RequestAsync(string toolName, string summary, CancellationToken ct = default)
    {
        var request = broker.Create(userId, toolName, summary, sessionId, userName, audit);
        _issued.Add(request.Id);
        try
        {
            await notify(request);
            return await broker.WaitAsync(request.Id, ct);
        }
        finally
        {
            broker.Remove(request.Id);
        }
    }

    /// <summary>本轮问答结束：把这一轮发出的请求全部作废</summary>
    public void CancelAll()
    {
        foreach (var id in _issued) broker.Remove(id);
    }
}
