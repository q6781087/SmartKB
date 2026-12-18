using SmartKB.Abstractions.Evaluation;

namespace SmartKB.AI.Evaluation;

/// <summary>
/// 评测指标计算：纯函数，输入每用例的命中情况，输出可落库的汇总。
/// 独立成纯函数是为了可测——指标算错一个分母，整轮评测就在骗人。
/// </summary>
public static class EvalMetrics
{
    /// <summary>按 TopK 截断的检索结果与期望文档，算出单用例结果</summary>
    public static EvalCaseResult Judge(
        long caseId, string question,
        IReadOnlyList<long> expectedDocIds,
        IReadOnlyList<(long DocumentId, long ChunkId)> retrieved,
        int topK)
    {
        // 检索结果按 TopK 截断后再判——候选层命中不算命中，口径必须跟线上一致
        var top = retrieved.Take(topK).Select(r => r.DocumentId).Distinct().ToList();

        // 用下标判命中，不用「DocumentId == 0 当哨兵」：文档 ID 目前从 1 自增是隐式约定，
        // 拿约定当逻辑，约定一变就是静默错判
        var hitIndex = top.FindIndex(expectedDocIds.Contains);
        var hit = hitIndex >= 0;
        var rank = hit ? hitIndex + 1 : (int?)null;
        var hitDocId = hit ? top[hitIndex] : (long?)null;
        var missing = expectedDocIds.Where(d => !top.Contains(d)).ToList();

        return new EvalCaseResult(caseId, question, hit, rank, hitDocId,
            missing, top);
    }

    /// <summary>HitRate@K 与 MRR。用例数为 0 时返回 0——空评测不是满分</summary>
    public static (double HitRate, double Mrr) Aggregate(IReadOnlyList<EvalCaseResult> results)
    {
        if (results.Count == 0) return (0, 0);

        var hits = results.Count(r => r.Hit);
        var hitRate = (double)hits / results.Count;

        var mrr = results.Sum(r => r.Hit ? 1.0 / r.FirstHitRank!.Value : 0.0) / results.Count;

        return (hitRate, mrr);
    }
}
