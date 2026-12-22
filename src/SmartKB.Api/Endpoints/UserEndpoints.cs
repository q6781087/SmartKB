using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Api.Audit;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 用户管理（仅管理员）。对应迁移前的 <c>UsersController</c>：
///   GET /api/users                               分页列表
///   POST /api/users                              新建
///   PUT /api/users/{id}                          修改
///   PUT /api/users/{id}/password                 重置密码
/// 类级 <c>[Authorize(Roles = "admin")]</c> 改为组级 <c>RequireRole</c>。
/// </summary>
public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users")
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin))
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("", GetList);
        group.MapPost("", Create);
        group.MapPut("/{id:long}", Update);
        group.MapPut("/{id:long}/password", ResetPassword);

        return app;
    }

    private static async Task<IResult> GetList(
        IUserService users, string? keyword = null, int page = 1, int pageSize = 20)
    {
        var (items, total) = await users.GetListAsync(keyword, page, pageSize);
        return Results.Ok(new { items, total, page, pageSize });
    }

    private static async Task<IResult> Create([FromBody] CreateUserRequest request, IUserService users)
        => Results.Ok(await users.CreateAsync(request));

    private static async Task<IResult> Update(
        long id, [FromBody] UpdateUserRequest request, IUserService users)
        => Results.Ok(await users.UpdateAsync(id, request));

    private static async Task<IResult> ResetPassword(
        long id, [FromBody] ResetPasswordRequest request, IUserService users)
    {
        await users.ResetPasswordAsync(id, request.NewPassword);
        return Results.Ok(new { message = "密码已重置" });
    }
}
