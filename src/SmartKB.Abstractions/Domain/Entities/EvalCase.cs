namespace SmartKB.Abstractions.Domain.Entities;

/// <summary>
/// 评测用例：一道"考题"。question 是用户问题，expected_doc_ids 是这道题应该命中的文档。
///
/// 为什么不做"标准答案"全文比对：回答是模型生成的自然语言，与标准答案逐字比对没有意义；
/// 评测第一版聚焦检索层——找不找得到、排第几名，这两个指标完全确定、不依赖模型判分。
/// expected_keywords 是可选的弱判定：命中文档的内容里应出现这些关键词。
/// </summary>
public class EvalCase
{
    public long Id { get; set; }

    public long KnowledgeBaseId { get; set; }

    /// <summary>用户问题（评测时按原句发起检索，不走追问改写——评测的是检索本身）</summary>
    public string Question { get; set; } = string.Empty;

    /// <summary>应命中的文档 ID 列表（jsonb）。判定：任一出现在 TopK 即命中；MRR 取首个命中的排名</summary>
    public string ExpectedDocIdsJson { get; set; } = "[]";

    /// <summary>可选：命中文档内容里应出现的关键词（jsonb），用于后续回答层评测</summary>
    public string ExpectedKeywordsJson { get; set; } = "[]";

    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
