using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Services;
using SmartKB.AI.Agent;
using Xunit;

namespace SmartKB.Tests.Agent;

/// <summary>
/// 工具循环的"闸"：模型反复要求调用工具时，循环在哪里停下来、停下来之后用户看到什么。
///
/// 背景事实（本文件用桩模型把它变成可跑的断言）：
/// SmartKB 的工具把错误转成文本返回给模型、从不抛异常（见 ChatOrchestrator 的 search_knowledge /
/// query_ledger），因此 FunctionInvokingChatClient 的"连续失败上限"（默认 3）永远不会触发——
/// 模型反复传错参数在框架看来是成功的工具调用。唯一的兜底是 MaximumIterationsPerRequest。
/// 前两组测试锁定框架默认行为（上限 40、耗尽后静默结束），防止框架升级悄悄改变收场语义；
/// 最后一组验证编排器自己的判定与配置钳制。
/// </summary>
public class ToolLoopGuardTests
{
    /// <summary>每一轮响应都要求再调一次工具的桩模型。Calls 记录内层模型被请求了几轮。</summary>
    private sealed class StubLoopClient : IChatClient
    {
        public int Calls { get; private set; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant,
                [new FunctionCallContent($"call-{Calls}", "echo")]);
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本桩只用于流式路径");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static async Task<(int InnerCalls, bool Threw, int TextChars)> RunLoopAsync(
        Action<FunctionInvokingChatClient>? configure = null)
    {
        var stub = new StubLoopClient();
        var pipeline = stub.AsBuilder().UseFunctionInvocation(configure: configure).Build();
        var agent = new ChatClientAgent(pipeline, name: "loop-test");
        var options = new ChatClientAgentRunOptions
        {
            ChatOptions = new ChatOptions
            {
                Tools = [AIFunctionFactory.Create(() => "ok", name: "echo", description: "测试工具")]
            }
        };

        var textChars = 0;
        var threw = false;
        try
        {
            await foreach (var update in agent.RunStreamingAsync(
                [new ChatMessage(ChatRole.User, "loop")],
                options: options,
                cancellationToken: TestContext.Current.CancellationToken))
            {
                textChars += update.Text?.Length ?? 0;
            }
        }
        catch (Exception)
        {
            threw = true;
        }

        return (stub.Calls, threw, textChars);
    }

    // 框架默认行为：上限 40 轮（+1 次初始请求 = 41 轮内层调用），耗尽后不抛异常、不产文本——静默结束。
    // 这正是"闸关了但没报警"：SmartKB 未显式配置时，模型陷入循环的代价是 41 次完整模型往返加一个空回答。
    // 本用例锁定该行为：框架升级若改变收场语义（如改为抛异常），这条测试会提醒重新核对收场代码。
    [Fact]
    public async Task DefaultConfig_ExhaustsAt40Rounds_Silently()
    {
        var (innerCalls, threw, textChars) = await RunLoopAsync();

        Assert.Equal(41, innerCalls);
        Assert.False(threw);
        Assert.Equal(0, textChars);
    }

    // 上限可配置：设为 3 后第 4 轮内层调用后停，收场同样是静默结束。
    [Fact]
    public async Task ConfiguredLimit_StopsOneRoundPastLimit()
    {
        var (innerCalls, threw, textChars) = await RunLoopAsync(
            configure: client => client.MaximumIterationsPerRequest = 3);

        Assert.Equal(4, innerCalls);
        Assert.False(threw);
        Assert.Equal(0, textChars);
    }

    // 耗尽判定：内层轮数超过上限且没有任何文本产出，才算耗尽。
    [Theory]
    [InlineData(9, 8, "", true)]   // 9 > 8 且无文本 → 耗尽
    [InlineData(8, 8, "", false)]  // 恰好在上限内（模型正常调了 7 次工具后收尾）→ 不算
    [InlineData(9, 8, "答案", false)] // 超了但有文本（框架收场语义变化时的保守路径）→ 不算
    [InlineData(1, 8, "", false)]  // 正常单轮问答 → 不算
    public void ToolLoopExhausted_JudgesOnlyWhenPastLimitWithoutText(
        int innerCalls, int maxIterations, string answerText, bool expected)
    {
        Assert.Equal(expected, ChatOrchestrator.ToolLoopExhausted(innerCalls, maxIterations, answerText));
    }
}

/// <summary>工具调用轮数上限的配置钳制：sys_settings 覆盖与默认基线两条路都受 2–20 约束</summary>
public class ToolLoopConfigTests
{
    private static System.Text.Json.JsonElement Json(object value) =>
        System.Text.Json.JsonSerializer.SerializeToElement(value);

    // sys_settings 覆盖超上限 → 钳到 20。
    [Fact]
    public void Override_AboveMax_Clamped()
    {
        var result = SettingsService.Apply(RagDefaults.Instance,
            new Dictionary<string, System.Text.Json.JsonElement> { ["rag.tool_loop_max_iterations"] = Json(99) });

        Assert.Equal(20, result.ToolLoopMaxIterations);
    }

    // 覆盖低于下限 → 钳到 2；正常值原样生效。
    [Fact]
    public void Override_BelowMin_Clamped_AndNormalValue_Applied()
    {
        var below = SettingsService.Apply(RagDefaults.Instance,
            new Dictionary<string, System.Text.Json.JsonElement> { ["rag.tool_loop_max_iterations"] = Json(0) });
        Assert.Equal(2, below.ToolLoopMaxIterations);

        var normal = SettingsService.Apply(RagDefaults.Instance,
            new Dictionary<string, System.Text.Json.JsonElement> { ["rag.tool_loop_max_iterations"] = Json(12) });
        Assert.Equal(12, normal.ToolLoopMaxIterations);
    }

    // 默认值：8 轮。客户不配置时不再落到框架默认 40。
    [Fact]
    public void Default_Is8Rounds_NotFrameworkDefault40()
    {
        var result = SettingsService.Apply(RagDefaults.Instance, new Dictionary<string, System.Text.Json.JsonElement>());

        Assert.Equal(8, result.ToolLoopMaxIterations);
        Assert.Equal(8, RagDefaults.Instance.ToolLoopMaxIterations);
    }

    // 后台配置项描述里已登记该键（前端表单按 Descriptors 渲染，漏登记则后台改不了）。
    [Fact]
    public void Descriptor_Registered()
    {
        Assert.Contains(RagDefaults.Descriptors, d => d.Key == "rag.tool_loop_max_iterations");
    }
}
