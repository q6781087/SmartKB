using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Api.Audit;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.Domain.Entities;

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
    private static async Task<IResult> GetList(ClaimsPrincipal user, IKnowledgeBaseService kbs)
        => Results.Ok(await kbs.GetListAsync(user.GetUserId(), user.IsAdmin()));

    private static async Task<IResult> Create(
        [FromBody] SaveKnowledgeBaseRequest request, IKnowledgeBaseService kbs)
        => Results.Ok(await kbs.CreateAsync(request));

    private static async Task<IResult> Update(
        long id, [FromBody] SaveKnowledgeBaseRequest request, IKnowledgeBaseService kbs)
        => Results.Ok(await kbs.UpdateAsync(id, request));

    private static async Task<IResult> Delete(long id, IKnowledgeBaseService kbs)
    {
        await kbs.DeleteAsync(id);
        return Results.Ok(new { message = "知识库已删除" });
    }

    private static async Task<IResult> GetPermissions(long kbId, IPermissionService permissions)
        => Results.Ok(await permissions.GetKbPermissionsAsync(kbId));

    private static async Task<IResult> Grant(
        [FromBody] GrantPermissionRequest request, IPermissionService permissions)
    {
        await permissions.GrantAsync(request);
        return Results.Ok(new { message = "授权成功" });
    }

    private static async Task<IResult> Revoke(long permissionId, IPermissionService permissions)
    {
        await permissions.RevokeAsync(permissionId);
        return Results.Ok(new { message = "已回收授权" });
    }
}
