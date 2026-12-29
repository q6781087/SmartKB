namespace SmartKB.AI.Cost;

/// <summary>成本预算配置（appsettings 的 Cost 节）</summary>
public sealed class CostOptions
{
    public const string SectionName = "Cost";

    /// <summary>模型单价表（元 / 百万 token）。空表 = 只记 token 不记金额。</summary>
    public List<ModelPriceRule> Pricing { get; set; } = [];

    /// <summary>预算闸开关，默认关</summary>
    public bool BudgetEnabled { get; set; }

    /// <summary>每日预算上限（元，人民币）。≤0 视为不设限。</summary>
    public decimal BudgetDailyCny { get; set; }

    /// <summary>预算计量范围：global（全局每日）/ kb（按知识库每日），默认 global</summary>
    public string BudgetScope { get; set; } = "global";
}
