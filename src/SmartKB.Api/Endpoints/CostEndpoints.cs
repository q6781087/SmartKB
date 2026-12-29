using System.Security.Claims;
using SmartKB.Api.Audit;
using SmartKB.Api.Problems;
using SmartKB.AI.Cost;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 成本账本统计（仅管理员）：按调用类别 / 模型 / 知识库范围 / 天拆解模型花费。
/// 与 /api/ai-usage 的区别：那是「一次问答」的观测，这是「每一次模型调用」的账——
/// 追问改写、评测生成、LLM 裁判都算进来，才是真实的钱。
/// </summary>
public static class CostEndpoints
{
    public static IEndpointRouteBuilder MapCostEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/cost")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("/summary", Summary);
        return app;
    }

    private static async Task<IResult> Summary(
        ClaimsPrincipal user, CostReportService report, int days = 30)
        => !user.IsAdmin()
            ? ProblemResponse.Forbidden()
            : Results.Ok(await report.GetSummaryAsync(Math.Clamp(days, 1, 365)));
}
