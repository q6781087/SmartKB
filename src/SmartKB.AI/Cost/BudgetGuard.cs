using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.AI.Cost;

/// <summary>预算闸判定结果：放行或拒绝（附给用户看的文案）</summary>
public sealed record BudgetDecision(bool Allowed, string? Reason = null);

/// <summary>
/// 每日预算闸：调用发出前查当天已花金额，超限直接拒绝，不烧 token。
///
/// 设计取舍：
/// - 只拦用户可反复触发的问答入口（ChatOrchestrator），评测/连通测试是管理员主动跑的，不走闸；
/// - 计量口径为「参与范围」：按知识库限额时把范围含该库的调用都算上（跨库不精确分摊）；
/// - 账本查询失败时放行（fail-open）并记日志——预算是止损，不能反过来成为问答的单点故障；
/// - 周期按 UTC 零点切（与 ai_cost_entries 的 CreatedAt=UtcNow 一致）。
/// </summary>
public sealed class BudgetGuard(
    IServiceScopeFactory scopeFactory,
    IOptions<CostOptions> options,
    ILogger<BudgetGuard> logger)
{
    public static DateTime UtcDayStart(DateTime now) => now.Date;

    /// <summary>纯函数：给定已花金额与上限，给出放行/拒绝判定</summary>
    public static BudgetDecision Decide(decimal spent, decimal limit, string scope)
    {
        if (limit <= 0) return new BudgetDecision(true);
        if (spent < limit) return new BudgetDecision(true);
        var unit = scope == "kb" ? "该知识库" : "系统";
        return new BudgetDecision(false,
            $"{unit}今日 AI 预算已用尽（已花 ¥{spent:F2} / 上限 ¥{limit:F2}），请联系管理员调整预算或稍后再试。");
    }

    /// <summary>
    /// 发请求前检查。kbScope 为单个库且配置为按库限额时按该库计量，否则全局计量。
    /// </summary>
    public async Task<BudgetDecision> CheckAsync(IReadOnlyList<long>? kbScope, CancellationToken ct = default)
    {
        var opt = options.Value;
        if (!opt.BudgetEnabled || opt.BudgetDailyCny <= 0)
            return new BudgetDecision(true);

        var since = UtcDayStart(DateTime.UtcNow);
        long? kbId = opt.BudgetScope == "kb" && kbScope is { Count: 1 } ? kbScope[0] : null;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ICostStore>();
            var spent = await store.SumCostAsync(since, kbId, ct);
            return Decide(spent, opt.BudgetDailyCny, opt.BudgetScope);
        }
        catch (Exception ex)
        {
            // fail-open：预算查询出错不阻断问答，记日志交给运维
            logger.LogWarning(ex, "预算闸查询失败，本次放行（fail-open）");
            return new BudgetDecision(true);
        }
    }
}
