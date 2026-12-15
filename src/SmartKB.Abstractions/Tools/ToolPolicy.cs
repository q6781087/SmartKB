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
