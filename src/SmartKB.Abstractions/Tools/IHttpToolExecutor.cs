namespace SmartKB.Abstractions.Tools;

/// <summary>工具调用结果：Success 供后台"试运行"显示，Output 是回给 LLM / 后台的文本</summary>
public record HttpToolResult(bool Success, string Output);

/// <summary>
/// 配置化 HTTP 工具执行器端口：把 LLM 给出的参数安全地填进管理员登记的 URL 模板并调用。
/// 实现与安全边界（host 固定、密钥只走环境变量、响应截断、失败降级）保留在 AI 层。
/// </summary>
public interface IHttpToolExecutor
{
    /// <summary>问答链路用：失败也返回可读文本，让模型能解释并继续回答</summary>
    Task<string> InvokeAsync(
        AgentToolDefinition definition,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken ct = default);

    /// <summary>后台试运行用：带明确的成功标记</summary>
    Task<HttpToolResult> InvokeDetailedAsync(
        AgentToolDefinition definition,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken ct = default);
}
