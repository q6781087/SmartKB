using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartKB.AI.Configuration;
using SmartKB.AI.Retrieval;
using SmartKB.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.AI.Evaluation;

/// <summary>
/// 评测运行器：把评测集里的每道题按线上预检索的口径跑一遍检索，算 HitRate@K 与 MRR。
///
/// 口径要点（评测结论只在口径一致时才有意义）：
/// - 同一检索服务（双路 + RRF 融合 + 重排，与问答预检索共用实现）；
/// - 同一 TopK（读 rag 配置中心当前值，运行时快照进 EvalRun.TopK）；
/// - 不带追问改写（评测的是检索，改写是另一层）、不带元数据过滤、不带文档级授权（caller=null）。
/// </summary>
public class EvalRunner(
    SmartKbDbContext db,
    IKnowledgeRetrievalService retrieval,
    IRagSettingsProvider settingsProvider,
    ILogger<EvalRunner> logger)
{
    public async Task<EvalRun> RunAsync(IEnumerable<long>? caseIds, string triggeredBy, CancellationToken ct = default)
    {
        var settings = await settingsProvider.GetAsync(ct);
        var topK = settings.TopK;

        var query = db.Set<EvalCase>().AsNoTracking().OrderBy(c => c.Id);
        if (caseIds is not null)
            query = (IOrderedQueryable<EvalCase>)query.Where(c => caseIds.Contains(c.Id));
        var cases = await query.ToListAsync(ct);

        var started = DateTime.UtcNow;
        var results = new List<EvalCaseResult>();

        foreach (var c in cases)
        {
            var expected = ParseIds(c.ExpectedDocIdsJson);
            try
            {
                var chunks = await retrieval.SearchAsync(c.Question, [c.KnowledgeBaseId], topK, null, null, ct);
                results.Add(EvalMetrics.Judge(c.Id, c.Question, expected,
                    chunks.Select(x => (x.DocumentId, x.ChunkId)).ToList(), topK));
            }
            catch (Exception ex)
            {
                // 单条失败按未命中计，评测不能因为一条坏用例中断；原因记日志
                logger.LogWarning(ex, "评测用例 {CaseId} 检索失败，按未命中计", c.Id);
                results.Add(EvalMetrics.Judge(c.Id, c.Question, expected, [], topK));
            }
        }

        var (hitRate, mrr) = EvalMetrics.Aggregate(results);
        var run = new EvalRun
        {
            TopK = topK,
            CaseCount = results.Count,
            HitRate = hitRate,
            Mrr = mrr,
            DurationMs = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            DetailsJson = JsonSerializer.Serialize(results),
            TriggeredBy = triggeredBy,
            CreatedAt = DateTime.UtcNow,
        };

        db.Set<EvalRun>().Add(run);
        await db.SaveChangesAsync(ct);
        return run;
    }

    private static List<long> ParseIds(string json)
    {
        try { return JsonSerializer.Deserialize<List<long>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
