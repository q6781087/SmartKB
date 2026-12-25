namespace SmartKB.Abstractions.Tools;

/// <summary>
/// 配置化 Agent 工具的公共策略常量与纯函数。
/// 放在契约层是因为「启用上限」与「主机白名单解析」同时被业务层（校验提示）
/// 与 AI 层（注册表装载）使用，放任一侧都会造成反向依赖。
/// </summary>
public static class ToolPolicy
{
    /// <summary>同时启用的工具数量上限</summary>
    public const int MaxEnabledTools = 20;

    /// <summary>
    /// 内置工具的保留名。配置化工具占用这些名字时，问答侧会跳过它改用内置实现——
    /// 这是兜底防线不是业务规则：名字冲突的正确处理在保存入口（见 AgentToolValidators），
    /// 而不是等问答时静默吞掉一个管理员以为已生效的工具。
    /// </summary>
    public static readonly IReadOnlyList<string> ReservedToolNames =
        ["search_knowledge", "query_ledger"];

    /// <summary>
    /// 工具名是否与内置工具保留名冲突：先 Trim 再 OrdinalIgnoreCase 比对，
    /// 防首尾空格与大小写变体绕过。所有入口（保存校验、定义构建、问答兜底、MCP 接入、
    /// DTO 冲突标记）共用这一处判定，避免多处各写一遍导致口径漂移。
    /// </summary>
    public static bool ConflictsWithBuiltIn(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        ReservedToolNames.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>解析逗号 / 分号 / 换行分隔的主机白名单，去重并丢弃超长项。</summary>
    public static IReadOnlyList<string> ParseAllowedHosts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split([';', ',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length <= 253)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
