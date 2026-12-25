using Microsoft.Extensions.AI;

namespace SmartKB.AI.Mcp;

/// <summary>
/// 外部 MCP Server 的工具来源。问答编排器在加载工具时调用它，
/// 把外部工具与内置工具、配置化 HTTP 工具一起交给模型。
/// </summary>
public interface IMcpClientToolProvider
{
    Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken ct = default);
}
