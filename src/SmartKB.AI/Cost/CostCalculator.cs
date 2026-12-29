using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.AI.Cost;

/// <summary>
/// 模型单价规则。价格单位为「人民币元 / 百万 token」，按调用时刻的生效时间选规则。
/// ModelPrefix 支持精确名、前缀匹配（如 "glm-4"）和 "*" 兜底。
/// 单价由部署方按实际采购价填写，代码不内置任何假设价格——宁可留空显示「未定价」，
/// 也不在账本里编造一个看起来很真的数字。
/// </summary>
public sealed record ModelPriceRule(
    string ModelPrefix,
    decimal InputPricePerMTok,
    decimal OutputPricePerMTok,
    DateTime? EffectiveFromUtc = null);

/// <summary>单价解析与金额计算（纯函数，可单测）</summary>
public static class CostCalculator
{
    private const decimal TokensPerUnit = 1_000_000m;

    /// <summary>
    /// 选单价：精确 &gt; 最长前缀 &gt; "*" 兜底；同优先级按生效时间取最新一条（不晚于 atUtc）。
    /// 没配到规则返回 null。
    /// </summary>
    public static ModelPriceRule? Resolve(
        IEnumerable<ModelPriceRule> rules, string model, DateTime atUtc)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;

        ModelPriceRule? best = null;
        var bestRank = -1;
        foreach (var rule in rules)
        {
            if (rule.EffectiveFromUtc is { } from && from > atUtc) continue;
            var prefix = rule.ModelPrefix.Trim();
            if (prefix.Length == 0) continue;

            int rank;
            if (prefix == "*") rank = 1;
            else if (string.Equals(prefix, model, StringComparison.OrdinalIgnoreCase)) rank = 1000 + prefix.Length;
            else if (model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) rank = 100 + prefix.Length;
            else continue;

            if (rank > bestRank ||
                (rank == bestRank && best?.EffectiveFromUtc is { } prev &&
                 rule.EffectiveFromUtc is { } cur && cur > prev))
            {
                best = rule;
                bestRank = rank;
            }
        }
        return best;
    }

    /// <summary>
    /// 计算一次调用的金额与单价快照。
    /// - token 未知（任一为 null）→ CostCny = null，不拿 0 冒充；
    /// - 单价未配 → 仍保留 token，但 InputPricePerMTok / OutputPricePerMTok / CostCny 全为 null。
    /// 单价快照写进账本后，之后调价不影响历史金额。
    /// </summary>
    public static (decimal? CostCny, decimal? InPrice, decimal? OutPrice) Calculate(
        int? inputTokens, int? outputTokens, ModelPriceRule? rule)
    {
        if (rule is null) return (null, null, null);
        if (inputTokens is null || outputTokens is null)
            return (null, rule.InputPricePerMTok, rule.OutputPricePerMTok);

        var cost = (inputTokens.Value / TokensPerUnit) * rule.InputPricePerMTok
                 + (outputTokens.Value / TokensPerUnit) * rule.OutputPricePerMTok;
        return (Math.Round(cost, 6), rule.InputPricePerMTok, rule.OutputPricePerMTok);
    }

    /// <summary>把算好的金额与单价快照填进账本行</summary>
    public static void Apply(AiCostEntry entry, ModelPriceRule? rule)
    {
        var (cost, inPrice, outPrice) = Calculate(entry.InputTokens, entry.OutputTokens, rule);
        entry.CostCny = cost;
        entry.InputPricePerMTok = inPrice;
        entry.OutputPricePerMTok = outPrice;
    }
}
