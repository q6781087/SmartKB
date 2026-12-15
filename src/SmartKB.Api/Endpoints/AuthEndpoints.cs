using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Api.Audit;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 认证与自助接口。与迁移前的 <c>AuthController</c> 一一对应：
///   POST /api/auth/login            获取 JWT（匿名）
///   GET  /api/auth/me               当前用户信息
///   POST /api/auth/change-password  修改自己的密码（用户自助）
/// 响应体与状态码保持不变；登录失败仍由 BusinessRuleException 经中间件转成 400 + {message}。
/// </summary>
public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // 审计挂在组上：组内所有端点都会经过过滤器，GET 由 ShouldRecord 自动跳过，
        // 避免将来新增写端点时漏挂
        var group = app.MapGroup("/api/auth").AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapPost("/login", Login).AllowAnonymous();
        group.MapGet("/me", Me).RequireAuthorization();
        group.MapPost("/change-password", ChangePassword).RequireAuthorization();

        return app;
    }

    private static async Task<IResult> Login(
        [FromBody] LoginRequest request, IAuthService authService)
        => Results.Ok(await authService.LoginAsync(request));

    private static IResult Me(ClaimsPrincipal user)
        => Results.Ok(new CurrentUserDto(
            user.GetUserId(),
            user.Identity?.Name ?? string.Empty,
            user.FindFirst("displayName")?.Value ?? string.Empty,
            user.IsAdmin(),
            user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList()));

    private static async Task<IResult> ChangePassword(
        [FromBody] ChangePasswordRequest request, ClaimsPrincipal user, IUserService userService)
    {
        await userService.ChangePasswordAsync(user.GetUserId(), request.OldPassword, request.NewPassword);
        return Results.Ok(new { message = "密码已修改" });
    }
}
