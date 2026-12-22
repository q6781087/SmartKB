using SmartKB.AI.Evaluation;

namespace SmartKB.Tests.Retrieval;

/// <summary>评测指标纯函数：指标算错一个分母，整轮评测就在骗人，所以单测守得住的一定要守</summary>
public class EvalMetricsTests
{
    // 首名命中，MRR 为 1。
    [Fact]
    public void FirstRankHit_YieldsReciprocalRankOfOne()
    {
        var r = EvalMetrics.Judge(1, "q", [11L], [(11L, 101L), (22L, 102L)], topK: 8);
        Assert.True(r.Hit);
        Assert.Equal(1, r.FirstHitRank);
        Assert.Empty(r.MissingDocIds);

        var (hitRate, mrr) = EvalMetrics.Aggregate([r]);
        Assert.Equal(1.0, hitRate);
        Assert.Equal(1.0, mrr);
    }

    // 第三名命中，MRR 为三分之一。
    [Fact]
    public void ThirdRankHit_YieldsReciprocalRankOfOneThird()
    {
        var r = EvalMetrics.Judge(1, "q", [33L],
            [(11L, 1L), (22L, 2L), (33L, 3L)], topK: 8);
        Assert.True(r.Hit);
        Assert.Equal(3, r.FirstHitRank);

        var (_, mrr) = EvalMetrics.Aggregate([r]);
        Assert.Equal(1.0 / 3, mrr, precision: 6);
    }

    // 超出 TopK 的命中不算，口径与线上一致。
    [Fact]
    public void TopK_ExcludesLowerRankedHits()
    {
        // TopK=2 时，期望文档排在第 3 位：检索结果里有，但不进 TopK，判未命中
        var r = EvalMetrics.Judge(1, "q", [33L],
            [(11L, 1L), (22L, 2L), (33L, 3L)], topK: 2);
        Assert.False(r.Hit);
        Assert.Null(r.FirstHitRank);
        Assert.Equal([33L], r.MissingDocIds);
    }

    // 一半用例命中时命中率为 0.5，MRR 按各用例的排名计算。
    [Fact]
    public void MixedHits_YieldHalfHitRateAndAverageReciprocalRanks()
    {
        var r1 = EvalMetrics.Judge(1, "q1", [11L], [(11L, 1L)], topK: 8);   // 第 1 名
        var r2 = EvalMetrics.Judge(2, "q2", [22L], [(99L, 1L)], topK: 8);  // 未命中

        var (hitRate, mrr) = EvalMetrics.Aggregate([r1, r2]);
        Assert.Equal(0.5, hitRate);
        Assert.Equal(0.5, mrr, precision: 6); // (1/1 + 0) / 2
    }

    // 期望文档未指定，判未命中，不是满分。
    [Fact]
    public void MissingExpectedDocument_CountsAsMiss()
    {
        // expected 为空时不可能"命中"：没有标准就不该得分
        var r = EvalMetrics.Judge(1, "q", [], [(11L, 1L)], topK: 8);
        Assert.False(r.Hit);

        var (hitRate, _) = EvalMetrics.Aggregate([r]);
        Assert.Equal(0.0, hitRate);
    }

    // 空评测集，指标为 0，不是满分。
    [Fact]
    public void EmptyEvaluationSet_ReturnsZeroMetrics()
    {
        var (hitRate, mrr) = EvalMetrics.Aggregate([]);
        Assert.Equal(0.0, hitRate);
        Assert.Equal(0.0, mrr);
    }

    // 重复文档去重，不影响排名判定。
    [Fact]
    public void DuplicateDocuments_DoNotDistortRank()
    {
        // 同一文档多个 chunk 命中：按文档去重后仍是一个命中
        var r = EvalMetrics.Judge(1, "q", [11L],
            [(11L, 1L), (11L, 2L), (11L, 3L)], topK: 8);
        Assert.True(r.Hit);
        Assert.Equal(1, r.FirstHitRank);
    }
}
