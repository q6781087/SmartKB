using System.Security.Claims;
using SmartKB.Api.Audit;
using SmartKB.Api.Problems;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>管理员维护检索评测用例、发起评测并查看历史。</summary>
public static class EvalEndpoints
{
    public static IEndpointRouteBuilder MapEvalEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/eval")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>()
            .AddEndpointFilter((context, next) => context.HttpContext.User.IsAdmin()
                ? next(context)
                : ValueTask.FromResult<object?>(ProblemResponse.Forbidden()));

        group.MapGet("/cases", GetCases);
        group.MapPost("/cases", UpsertCase);
        group.MapDelete("/cases/{id:long}", DeleteCase);
        group.MapPost("/runs", Run);
        group.MapGet("/runs", GetRuns);
        group.MapPost("/answer-runs", RunAnswer);
        group.MapGet("/answer-runs", GetAnswerRuns);
        return app;
    }

    private static async Task<IResult> GetCases(long? kbId, IEvalService service, CancellationToken ct) =>
        Results.Ok(await service.GetCasesAsync(kbId, ct));

    private static async Task<IResult> UpsertCase(EvalCaseUpsertDto dto, IEvalService service, CancellationToken ct)
    {
        var id = await service.UpsertCaseAsync(dto, ct);
        return id is null ? Results.NotFound() : Results.Ok(new { id });
    }

    private static async Task<IResult> DeleteCase(long id, IEvalService service, CancellationToken ct) =>
        await service.DeleteCaseAsync(id, ct) ? Results.Ok() : Results.NotFound();

    private static async Task<IResult> Run(
        EvalRunRequestDto dto, ClaimsPrincipal user, IEvalService service, CancellationToken ct) =>
        Results.Ok(await service.RunAsync(dto.CaseIds, user.FindFirstValue(ClaimTypes.Name) ?? "unknown", ct));

    private static async Task<IResult> GetRuns(
        IEvalService service, CancellationToken ct, int page = 1, int pageSize = 20)
    {
        var (total, items) = await service.GetRunsAsync(page, pageSize, ct);
        return Results.Ok(new { total, items });
    }

    private static async Task<IResult> RunAnswer(
        EvalRunRequestDto dto, ClaimsPrincipal user, IEvalService service, CancellationToken ct) =>
        Results.Ok(await service.RunAnswerAsync(dto.CaseIds, user.FindFirstValue(ClaimTypes.Name) ?? "unknown", ct));

    private static async Task<IResult> GetAnswerRuns(
        IEvalService service, CancellationToken ct, int page = 1, int pageSize = 20)
    {
        var (total, items) = await service.GetAnswerRunsAsync(page, pageSize, ct);
        return Results.Ok(new { total, items });
    }
}
