using System.Security.Claims;
using HandlerR.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Api.Audit;
using SmartKB.Api.Problems;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.AgentTools;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 配置化 Agent 工具管理（仅管理员）：登记一个内部 HTTP 接口，问答时 LLM 可按需调用。
/// 密钥不经过本接口——只能由运维在服务端设置环境变量，这里只登记变量名。
/// 所有写操作由组级 <see cref="AuditLogEndpointFilter"/> 自动记录（只记元数据，不记请求体）。
///
/// 对应迁移前的 <c>AgentToolsController</c>：
///   GET    /api/agent-tools
///   GET    /api/agent-tools/{id}
///   POST   /api/agent-tools
///   PUT    /api/agent-tools/{id}
///   DELETE /api/agent-tools/{id}
///   PATCH  /api/agent-tools/{id}/enabled
///   POST   /api/agent-tools/test
///   GET    /api/agent-tools/{id}/grants
///   PUT    /api/agent-tools/{id}/grants
/// </summary>
public static class AgentToolEndpoints
{
    public static IEndpointRouteBuilder MapAgentToolEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/agent-tools")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("", List);
        group.MapGet("/{id:long}", Get);
        group.MapPost("", Create);
        group.MapPut("/{id:long}", Update);
        group.MapDelete("/{id:long}", Delete);
        group.MapPatch("/{id:long}/enabled", SetEnabled);
        group.MapPost("/test", Test);
        group.MapGet("/{id:long}/grants", GetGrants);
        group.MapPut("/{id:long}/grants", SetGrants);

        return app;
    }

    private static async Task<IResult> List(
        ClaimsPrincipal user, ISender sender, CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new ListAgentToolsQuery(), ct));

    private static async Task<IResult> Get(
        long id, ClaimsPrincipal user, ISender sender, CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new GetAgentToolQuery(id), ct));

    private static async Task<IResult> Create(
        [FromBody] AgentToolUpsertDto dto, ClaimsPrincipal user, ISender sender,
        CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new CreateAgentToolCommand(dto), ct));

    private static async Task<IResult> Update(
        long id, [FromBody] AgentToolUpsertDto dto, ClaimsPrincipal user,
        ISender sender, CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new UpdateAgentToolCommand(id, dto), ct));

    private static async Task<IResult> Delete(
        long id, ClaimsPrincipal user, ISender sender, CancellationToken ct)
    {
        if (!user.IsAdmin()) return ProblemResponse.Forbidden();
        await sender.SendAsync(new DeleteAgentToolCommand(id), ct);
        return Results.Ok(new { message = "已删除" });
    }

    /// <summary>启停（不必打开编辑表单）</summary>
    private static async Task<IResult> SetEnabled(
        long id, [FromBody] SetEnabledDto body, ClaimsPrincipal user,
        ISender sender, CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new SetAgentToolEnabledCommand(id, body.Enabled), ct));

    /// <summary>试运行：用给定参数真实调用一次，返回上游文本（会真实产生副作用，仅用于只读接口）</summary>
    private static async Task<IResult> Test(
        [FromBody] AgentToolTestDto dto, ClaimsPrincipal user, ISender sender,
        CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new TestAgentToolCommand(dto), ct));

    /// <summary>查看调用白名单（空 = 公开）</summary>
    private static async Task<IResult> GetGrants(
        long id, ClaimsPrincipal user, ISender sender, CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new GetAgentToolGrantsQuery(id), ct));

    /// <summary>全量覆盖调用白名单；传空列表恢复公开</summary>
    private static async Task<IResult> SetGrants(
        long id, [FromBody] SetToolGrantsDto dto, ClaimsPrincipal user,
        ISender sender, CancellationToken ct)
        => !user.IsAdmin() ? ProblemResponse.Forbidden()
            : Results.Ok(await sender.SendAsync(new SetAgentToolGrantsCommand(id, dto), ct));
}

/// <summary>启停请求体（原定义在 AgentToolsController 内，随迁移平移）</summary>
public record SetEnabledDto(bool Enabled);
