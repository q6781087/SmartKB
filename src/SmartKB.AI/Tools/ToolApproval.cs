using System.Collections.Concurrent;

namespace SmartKB.AI.Tools;

/// <summary>推给前端的审批请求；只含展示所需信息，不含密钥</summary>
public sealed record ToolApprovalRequest(
    string Id, string UserId, string ToolName, string Summary);

/// <summary>
/// 工具调用前的审批门。默认实现直接放行，用于网关、后台试运行和单元测试；
/// 问答链路传入基于 SignalR 的实现，由用户决定是否执行。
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
/// </summary>
public sealed class ApprovalBroker
{
    private sealed record Pending(
        string UserId, TaskCompletionSource<bool> Tcs, CancellationTokenSource Timeout);

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly TimeSpan _timeout;

    public ApprovalBroker(TimeSpan? timeout = null) =>
        _timeout = timeout ?? TimeSpan.FromSeconds(90);

    public ToolApprovalRequest Create(string userId, string toolName, string summary)
    {
        var id = Guid.NewGuid().ToString("N");
        var timeout = new CancellationTokenSource(_timeout);
        var pending = new Pending(
            userId,
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            timeout);
        _pending[id] = pending;
        // 超时按拒绝处理。不自动执行工具——宁可让用户再问一次。
        timeout.Token.Register(() => pending.Tcs.TrySetResult(false));
        return new ToolApprovalRequest(id, userId, toolName, summary);
    }

    public async Task<bool> WaitAsync(string id, CancellationToken ct)
    {
        if (!_pending.TryGetValue(id, out var pending)) return false;
        // 客户端断开也按拒绝处理
        using var reg = ct.Register(() => pending.Tcs.TrySetResult(false));
        return await pending.Tcs.Task;
    }

    /// <summary>用户决定；请求不属于该用户时返回 false（防止冒领别人的审批）</summary>
    public bool Decide(string id, bool approved, string userId)
    {
        if (!_pending.TryGetValue(id, out var pending)) return false;
        if (!string.Equals(pending.UserId, userId, StringComparison.Ordinal)) return false;
        if (!pending.Tcs.TrySetResult(approved)) return false;
        pending.Timeout.Cancel();
        return true;
    }

    public void Remove(string id)
    {
        if (!_pending.TryRemove(id, out var pending)) return;
        // 请求被撤销时立刻唤醒等待方，避免一直挂到超时
        pending.Tcs.TrySetResult(false);
        pending.Timeout.Cancel();
        pending.Timeout.Dispose();
    }
}

/// <summary>一次问答的审批门：创建请求 → 通知前端 → 等用户决定</summary>
public sealed class ApprovalGate(
    ApprovalBroker broker,
    string userId,
    Func<ToolApprovalRequest, Task> notify) : IToolApprovalGate
{
    private readonly ConcurrentBag<string> _issued = [];

    public async Task<bool> RequestAsync(string toolName, string summary, CancellationToken ct = default)
    {
        var request = broker.Create(userId, toolName, summary);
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
