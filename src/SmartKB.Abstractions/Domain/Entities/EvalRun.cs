namespace SmartKB.Abstractions.Domain.Entities;

/// <summary>
/// 一次评测运行的汇总结果。评测口径与线上预检索一致：同一检索服务、同一 TopK 配置、
/// 不带追问改写与元数据过滤——评测改的是检索本身，不是某个问答链路的特调。
/// </summary>
public class EvalRun
{
    public long Id { get; set; }

    /// <summary>本次评测的 TopK（记录下来，指标必须连同口径一起看）</summary>
    public int TopK { get; set; }

    public int CaseCount { get; set; }

    /// <summary>HitRate@TopK：应命中文档出现在 TopK 的用例比例（0-1）</summary>
    public double HitRate { get; set; }

    /// <summary>MRR：首个命中排名倒数的均值（0-1，1 表示全部第一名命中）</summary>
    public double Mrr { get; set; }

    /// <summary>总耗时（毫秒），评测也要看成本</summary>
    public int DurationMs { get; set; }

    /// <summary>每用例明细（jsonb）：问题、命中与否、首命中排名、命中了哪个文档、缺失的期望文档</summary>
    public string DetailsJson { get; set; } = "[]";

    /// <summary>触发人（管理员）</summary>
    public string TriggeredBy { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
