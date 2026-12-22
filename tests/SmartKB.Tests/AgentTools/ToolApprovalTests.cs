using Microsoft.Extensions.AI;
using SmartKB.AI.Tools;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.AgentTools;

public class ToolApprovalTests
{
    private static AgentToolDefinition Definition(bool requiresApproval) => new(
        1, "do_action", "下发操作", "需要确认的工具", "POST", "https://example.com/api",
        null, [], RequiresApproval: requiresApproval);

    private sealed class CountingExecutor : IHttpToolExecutor
    {
        public int Calls { get; private set; }

        public Task<string> InvokeAsync(
            AgentToolDefinition definition, IReadOnlyDictionary<string, object?> arguments,
            CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult("已调用上游");
        }

        public Task<HttpToolResult> InvokeDetailedAsync(
            AgentToolDefinition definition, IReadOnlyDictionary<string, object?> arguments,
            CancellationToken ct = default) => Task.FromResult(new HttpToolResult(true, "已调用上游"));
    }

    private sealed class FixedGate(bool approved) : IToolApprovalGate
    {
        public string? LastSummary { get; private set; }
        public string? LastToolName { get; private set; }

        public Task<bool> RequestAsync(string toolName, string summary, CancellationToken ct = default)
        {
            LastToolName = toolName;
            LastSummary = summary;
            return Task.FromResult(approved);
        }
    }

    private sealed class ThrowingGate : IToolApprovalGate
    {
        public Task<bool> RequestAsync(string toolName, string summary, CancellationToken ct = default) =>
            throw new InvalidOperationException("推送失败");
    }

    // 批准后才调用上游。
    [Fact]
    public async Task Approval_CallsUpstreamOnlyAfterConsent()
    {
        var executor = new CountingExecutor();
        var gate = new FixedGate(true);
        var function = new ConfiguredHttpToolFunction(Definition(true), executor, approvalGate: gate);

        var result = await function.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Equal("已调用上游", result);
        Assert.Equal(1, executor.Calls);
        Assert.Equal("下发操作", gate.LastToolName);
    }

    // 拒绝时不调用上游。
    [Fact]
    public async Task Rejection_SkipsUpstreamCall()
    {
        var executor = new CountingExecutor();
        var function = new ConfiguredHttpToolFunction(
            Definition(true), executor, approvalGate: new FixedGate(false));

        var result = await function.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Contains("未执行", result?.ToString() ?? "");
        Assert.Equal(0, executor.Calls);
    }

    // 审批环节出错也不调用上游。
    [Fact]
    public async Task ApprovalFailure_SkipsUpstreamCall()
    {
        var executor = new CountingExecutor();
        var function = new ConfiguredHttpToolFunction(
            Definition(true), executor, approvalGate: new ThrowingGate());

        var result = await function.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Contains("未执行", result?.ToString() ?? "");
        Assert.Equal(0, executor.Calls);
    }

    // 未要求确认的工具直接调用。
    [Fact]
    public async Task UnrestrictedTool_CallsUpstreamWithoutConfirmation()
    {
        var executor = new CountingExecutor();
        var gate = new FixedGate(false);
        var function = new ConfiguredHttpToolFunction(Definition(false), executor, approvalGate: gate);

        await function.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Equal(1, executor.Calls);
        Assert.Null(gate.LastSummary);
    }

    // 需要人工确认但未配置审批门时拒绝调用。
    [Fact]
    public async Task MissingGate_DeniesToolsRequiringApproval()
    {
        // 网关等无弹窗链路：approvalGate 为 null。需要确认的工具必须拒绝，不能静默放行
        var executor = new CountingExecutor();
        var function = new ConfiguredHttpToolFunction(Definition(true), executor);

        var result = await function.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Contains("未执行", result?.ToString() ?? "");
        Assert.Equal(0, executor.Calls);
    }

    // 审批摘要包含参数值。
    [Fact]
    public async Task ApprovalSummary_IncludesArgumentValues()
    {
        var gate = new FixedGate(true);
        var function = new ConfiguredHttpToolFunction(
            Definition(true), new CountingExecutor(), approvalGate: gate);
        var args = new AIFunctionArguments { ["device_no"] = "M-03", ["count"] = 2 };

        await function.InvokeAsync(args, TestContext.Current.CancellationToken);

        Assert.Contains("M-03", gate.LastSummary ?? "");
        Assert.Contains("count=2", gate.LastSummary ?? "");
    }

    // 超长摘要硬截断到 500 字符以内。
    [Fact]
    public async Task ApprovalSummary_TruncatesTo500Characters()
    {
        // 审计表列是 varchar(500)：摘要超长会让落库悄悄失败，所以必须硬截断
        var gate = new FixedGate(true);
        var function = new ConfiguredHttpToolFunction(
            Definition(true), new CountingExecutor(), approvalGate: gate);
        var args = new AIFunctionArguments
        {
            ["device_no"] = new string('X', 600),
            ["reason"] = new string('Y', 600)
        };

        await function.InvokeAsync(args, TestContext.Current.CancellationToken);

        var summary = gate.LastSummary ?? "";
        Assert.True(summary.Length <= ConfiguredHttpToolFunction.MaxSummaryChars,
            $"摘要长度 {summary.Length} 超过上限 {ConfiguredHttpToolFunction.MaxSummaryChars}");
        Assert.EndsWith("…", summary);
    }

    // 用户作出决定后，Broker 将结果返回给等待方。
    [Fact]
    public async Task Broker_ReturnsUserDecisionToWaiter()
    {
        var broker = new ApprovalBroker();
        var request = broker.Create("u-1", "下发操作", "device_no=M-03");
        var waiting = broker.WaitAsync(request.Id, CancellationToken.None);

        Assert.True(broker.Decide(request.Id, true, "u-1"));
        Assert.True(await waiting);
    }

    // 用户拒绝后，Broker 向等待方返回 false。
    [Fact]
    public async Task Broker_ReturnsFalseOnRejection()
    {
        var broker = new ApprovalBroker();
        var request = broker.Create("u-1", "下发操作", "摘要");
        var waiting = broker.WaitAsync(request.Id, CancellationToken.None);

        broker.Decide(request.Id, false, "u-1");

        Assert.False(await waiting);
    }

    // Broker 拒绝其他用户代为审批。
    [Fact]
    public async Task Broker_RejectsDecisionsFromOtherUsers()
    {
        var broker = new ApprovalBroker();
        var request = broker.Create("u-1", "下发操作", "摘要");
        var waiting = broker.WaitAsync(request.Id, CancellationToken.None);

        Assert.False(broker.Decide(request.Id, true, "u-2"));
        Assert.True(broker.Decide(request.Id, true, "u-1"));
        Assert.True(await waiting);
    }

    // 服务端断开后，Broker 使待处理请求失效。
    [Fact]
    public async Task Broker_InvalidatesRequestsOnServerDisconnect()
    {
        var broker = new ApprovalBroker();
        var request = broker.Create("u-1", "下发操作", "摘要");
        broker.Remove(request.Id);

        Assert.False(broker.Decide(request.Id, true, "u-1"));
        Assert.False(await broker.WaitAsync(request.Id, CancellationToken.None));
    }

    // Broker 将审批超时视为拒绝。
    [Fact]
    public async Task Broker_TreatsTimeoutAsRejection()
    {
        var broker = new ApprovalBroker(TimeSpan.FromMilliseconds(40));
        var request = broker.Create("u-1", "下发操作", "摘要");

        Assert.False(await broker.WaitAsync(request.Id, CancellationToken.None));
    }

    // 审批门通知前端后等待用户决定。
    [Fact]
    public async Task Gate_NotifiesClientAndWaitsForDecision()
    {
        var broker = new ApprovalBroker();
        ToolApprovalRequest? seen = null;
        var gate = new ApprovalGate(broker, "u-1", req =>
        {
            seen = req;
            broker.Decide(req.Id, true, "u-1");
            return Task.CompletedTask;
        });

        Assert.True(await gate.RequestAsync("下发操作", "device_no=M-03", TestContext.Current.CancellationToken));
        Assert.NotNull(seen);
        Assert.Equal("u-1", seen!.UserId);
        Assert.Contains("M-03", seen.Summary);
    }

    // 问答结束时未处理的审批请求失效。
    [Fact]
    public async Task Gate_InvalidatesPendingRequestsWhenChatEnds()
    {
        var broker = new ApprovalBroker();
        var notified = new TaskCompletionSource<ToolApprovalRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ApprovalGate(broker, "u-1", req =>
        {
            notified.TrySetResult(req);
            return Task.CompletedTask;
        });
        var call = gate.RequestAsync("下发操作", "摘要", TestContext.Current.CancellationToken);
        var request = await notified.Task;

        gate.CancelAll();

        Assert.False(broker.Decide(request.Id, true, "u-1"));
        Assert.False(await call);
    }

    // 将工具实体映射为定义时保留审批标记。
    [Fact]
    public void EntityMapping_PreservesApprovalRequirement()
    {
        var entity = new AgentTool
        {
            Id = 7,
            Name = "do_action",
            DisplayName = "下发操作",
            Description = "desc",
            HttpMethod = "POST",
            UrlTemplate = "https://example.com/api",
            ParametersJson = "[]",
            AllowedKbIdsJson = "[]",
            RequiresApproval = true
        };

        Assert.True(AgentToolRegistry.FromEntity(entity).RequiresApproval);
    }
}
