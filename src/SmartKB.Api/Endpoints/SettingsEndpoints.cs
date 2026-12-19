using System.Text.Json;
using HandlerR.Abstractions;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Api.Audit;
using SmartKB.Api.Problems;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.Settings;

namespace SmartKB.Api.Endpoints;

public static class SettingsEndpoints
{
    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>()
            .AddEndpointFilter((context, next) => context.HttpContext.User.IsAdmin()
                ? next(context)
                : ValueTask.FromResult<object?>(ProblemResponse.Forbidden()));

        group.MapGet("", GetAll);
        group.MapPut("", Update);
        group.MapPost("/reset", Reset);
        group.MapPost("/models/rebuild", Rebuild);
        group.MapPost("/models/cancel", Cancel);
        group.MapPost("/models/test", Test);
        return app;
    }

    private static async Task<IResult> GetAll(ISender sender, CancellationToken ct) =>
        Results.Ok(await sender.SendAsync(new GetSettingsQuery(), ct));

    private static async Task<IResult> Update(
        [FromBody] Dictionary<string, JsonElement> updates, ISender sender, CancellationToken ct)
    {
        var effective = await sender.SendAsync(new UpdateSettingsCommand(updates), ct);
        return Results.Ok(new { effective, message = "配置已保存；嵌入模型如需重建，请在模型页执行重建并应用" });
    }

    private static async Task<IResult> Reset(ISender sender, CancellationToken ct) =>
        Results.Ok(await sender.SendAsync(new ResetSettingsCommand(), ct));

    private static async Task<IResult> Rebuild(ISender sender, CancellationToken ct)
    {
        await sender.SendAsync(new QueueEmbeddingRebuildCommand(), ct);
        return Results.Json(new { message = "重建已排队；完成前继续使用原嵌入模型" },
            statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> Cancel(ISender sender, CancellationToken ct)
    {
        await sender.SendAsync(new CancelEmbeddingRebuildCommand(), ct);
        return Results.Ok(new { message = "已放弃待应用的嵌入配置" });
    }

    private static async Task<IResult> Test([FromBody] ModelTestRequest request, ISender sender, CancellationToken ct)
    {
        var result = await sender.SendAsync(new TestModelConnectionCommand(request), ct);
        // 表单错误沿用 400，远程模型失败通过 200 + 测试结果返回。
        return result.Code switch
        {
            "invalid_kind" => Results.BadRequest(new { message = result.Message }),
            "invalid_configuration" => Results.BadRequest(result),
            _ => Results.Ok(result)
        };
    }
}
