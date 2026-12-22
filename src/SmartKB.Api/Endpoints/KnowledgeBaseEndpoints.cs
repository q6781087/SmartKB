using HandlerR.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Api.Audit;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.Permissions;
using SmartKB.Application.Features.KnowledgeBases;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 知识库与授权管理。对应迁移前的 <c>KnowledgeBasesController</c>：
///   GET    /api/kbs                          列表（非管理员只返回被授权的库）
///   POST   /api/kbs                          新建（admin/kb_manager）
///   PUT    /api/kbs/{id}                     修改（admin/kb_manager）
///   DELETE /api/kbs/{id}                     删除（admin）
///   GET    /api/kbs/{kbId}/permissions       库授权列表（admin/kb_manager）
///   POST   /api/kbs/permissions              授予（admin/kb_manager）
///   DELETE /api/kbs/permissions/{permissionId}  回收（admin/kb_manager）
/// </summary>
public static class KnowledgeBaseEndpoints
{
    public static IEndpointRouteBuilder MapKnowledgeBaseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/kbs")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("", GetList);

        group.MapPost("", Create)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));
        group.MapPut("/{id:long}", Update)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));
        group.MapDelete("/{id:long}", Delete)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin));

        group.MapGet("/{kbId:long}/permissions", GetPermissions)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));
        group.MapPost("/permissions", Grant)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));
        group.MapDelete("/permissions/{permissionId:long}", Revoke)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));

        return app;
    }

    /// <summary>知识库列表：非管理员只返回被授权的库</summary>
    private static async Task<IResult> GetList(ISender sender, CancellationToken ct)
        => Results.Ok(await sender.SendAsync(new ListKnowledgeBasesQuery(), ct));

    private static async Task<IResult> Create(
        [FromBody] SaveKnowledgeBaseRequest request, ISender sender, CancellationToken ct)
        => Results.Ok(await sender.SendAsync(new CreateKnowledgeBaseCommand(request), ct));

    private static async Task<IResult> Update(
        long id, [FromBody] SaveKnowledgeBaseRequest request, ISender sender, CancellationToken ct)
        => Results.Ok(await sender.SendAsync(new UpdateKnowledgeBaseCommand(id, request), ct));

    private static async Task<IResult> Delete(long id, ISender sender, CancellationToken ct)
    {
        await sender.SendAsync(new DeleteKnowledgeBaseCommand(id), ct);
        return Results.Ok(new { message = "知识库已删除" });
    }

    private static async Task<IResult> GetPermissions(long kbId, ISender sender, CancellationToken ct)
        => Results.Ok(await sender.SendAsync(new ListKbPermissionsQuery(kbId), ct));

    private static async Task<IResult> Grant(
        [FromBody] GrantPermissionRequest request, ISender sender, CancellationToken ct)
    {
        await sender.SendAsync(new GrantPermissionCommand(request), ct);
        return Results.Ok(new { message = "授权成功" });
    }

    private static async Task<IResult> Revoke(long permissionId, ISender sender, CancellationToken ct)
    {
        await sender.SendAsync(new RevokePermissionCommand(permissionId), ct);
        return Results.Ok(new { message = "已回收授权" });
    }
}
