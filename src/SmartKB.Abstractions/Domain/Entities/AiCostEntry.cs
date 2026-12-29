namespace SmartKB.Abstractions.Domain.Entities;

/// <summary>
/// 调用级成本账本：每一次经过 IChatClient 的模型调用记一条（问答、追问改写、评测生成、
/// LLM 裁判、模型连通测试都进这本账）。与 ai_invocation_logs 的区别：
/// - ai_invocation_logs 是「一次问答」的观测（含会话、问题、TTFT、工具次数、成功率）；
/// - ai_cost_entries 是「一次模型调用」的账（含单价快照、金额、调用类别、知识库范围）。
/// 一次问答会产生 1 条观测 + 多条成本账（改写、主循环若干轮模型往返）。
/// </summary>
public class AiCostEntry
{
    public long Id { get; set; }

    /// <summary>调用类别（chat / rewrite / eval_answer / eval_judge / model_test / unknown）</summary>
    public string Category { get; set; } = "unknown";

    /// <summary>实际模型名（可切换包装解析后的运行时模型）</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>调用发起用户（评测/连通测试可能无用户）</summary>
    public long? UserId { get; set; }

    /// <summary>问答会话（评测/连通测试无会话）</summary>
    public long? SessionId { get; set; }

    /// <summary>知识库范围快照（逗号分隔的库 Id；管理员未限定时为 "all"）。
    /// 注意：一次调用可能覆盖多个库，金额记在「参与范围」上，不做精确分摊。</summary>
    public string? KnowledgeBaseScope { get; set; }

    public int? InputTokens { get; set; }

    public int? OutputTokens { get; set; }

    public int? TotalTokens { get; set; }

    /// <summary>命中单价快照：输入单价（元 / 百万 token）。调价后历史账不受影响。</summary>
    public decimal? InputPricePerMTok { get; set; }

    /// <summary>命中单价快照：输出单价（元 / 百万 token）</summary>
    public decimal? OutputPricePerMTok { get; set; }

    /// <summary>本次调用金额（元，人民币）。token 未知或单价未配时为 null——不编造 0 元。</summary>
    public decimal? CostCny { get; set; }

    /// <summary>调用耗时（毫秒）</summary>
    public int DurationMs { get; set; }

    public bool Success { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
