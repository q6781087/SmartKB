namespace SmartKB.Abstractions.Domain.Entities;

/// <summary>
/// 一次回答层评测运行的汇总。与检索层 EvalRun 分表：两者花钱方式不同——
/// 检索层只有向量与数据库成本，回答层每道题要烧两次 LLM（生成答案 + 裁判），
/// 分开存才能各自看趋势、各自控制成本。
///
/// 口径（必须连同指标一起看）：
/// - 证据固定：每题用当前 TopK 检索一次，把片段原文喂给模型作答，不带工具、不带追问改写。
///   评测的是「给定证据，模型能否答对」，检索找没找到由检索层指标负责；
/// - 温度 0：评测要可复现，线上创意性参数不进评测；
/// - 裁判与被评共用同一对话模型配置，判分失败单独计数（JudgeErrorCount），不混进通过率。
/// </summary>
public class EvalAnswerRun
{
    public long Id { get; set; }

    /// <summary>本次评测的 TopK 口径快照</summary>
    public int TopK { get; set; }

    public int CaseCount { get; set; }

    /// <summary>关键词通过率：期望关键词全部出现在答案里的用例比例（确定性判定，0-1）</summary>
    public double KeywordPassRate { get; set; }

    /// <summary>回答通过率：裁判判 Pass 的用例比例（0-1）</summary>
    public double AnswerPassRate { get; set; }

    /// <summary>判分失败数（答案生成失败 / 裁判调用失败 / 裁判输出不可解析）。不算答错，单独计数</summary>
    public int JudgeErrorCount { get; set; }

    /// <summary>被评的对话模型名（口径快照）</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>总耗时（毫秒）。回答层评测比检索层贵得多，成本也是指标</summary>
    public int DurationMs { get; set; }

    /// <summary>每用例明细（jsonb）：答案、关键词命中/缺失、裁判结论与理由</summary>
    public string DetailsJson { get; set; } = "[]";

    public string TriggeredBy { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
