using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Api.Audit;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 角色管理（仅管理员）。对应迁移前的 <c>RolesController</c>：
///   GET    /api/roles
///   POST   /api/roles
///   DELETE /api/roles/{id}
/// 类级 <c>[Authorize(Roles = "admin")]</c> 改为组级 <c>RequireRole</c>，401/403 语义一致。
/// </summary>
public static class RoleEndpoints
{
    public static IEndpointRouteBuilder MapRoleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/roles")
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin))
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("", GetList);
        group.MapPost("", Create);
        group.MapDelete("/{id:long}", Delete);

        return app;
    }

    private static async Task<IResult> GetList(IRoleService roles)
        => Results.Ok(await roles.GetListAsync());

    private static async Task<IResult> Create([FromBody] CreateRoleRequest request, IRoleService roles)
        => Results.Ok(await roles.CreateAsync(request));

    private static async Task<IResult> Delete(long id, IRoleService roles)
    {
        await roles.DeleteAsync(id);
        return Results.Ok(new { message = "角色已删除" });
    }
}
