using Microsoft.AspNetCore.Mvc;
using ModelContextProtocol.Server;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.Api.Gateway;

namespace SmartKB.Api.Mcp;

/// <summary>
/// MCP Server 装配：/mcp 走 Streamable HTTP（Stateless），鉴权复用 Gateway 的
/// IGatewayAuthenticator（静态服务间 Key 或现有 JWT），不另开凭据体系。
///
/// Stateless 是刻意选择：每个 HTTP 请求独立鉴权、独立算知识库范围，
/// 身份不会随长会话跨请求滞留，多实例部署也不需要会话亲和。
/// </summary>
public static class McpEndpointExtensions
{
    private const string Route = "/mcp";

    public static IServiceCollection AddSmartKmMcp(this IServiceCollection services)
    {
        services.AddMcpServer()
            .WithTools<SmartKmMcpTools>()
            .WithHttpTransport(o => o.Stateless = true);
        return services;
    }

    /// <summary>只在 Mcp:ServerEnabled=true 时挂中间件与端点，默认关闭不留可达面。</summary>
    public static WebApplication UseSmartKmMcp(this WebApplication app, IConfiguration configuration)
    {
        var options = configuration.GetSection(McpOptions.SectionName).Get<McpOptions>() ?? new();
        if (!options.ServerEnabled) return app;

        app.UseWhen(
            ctx => ctx.Request.Path.StartsWithSegments(Route),
            branch => branch.Use(async (ctx, next) =>
            {
                var authenticator = ctx.RequestServices.GetRequiredService<IGatewayAuthenticator>();
                GatewayIdentity? identity;
                try
                {
                    identity = await authenticator.AuthenticateAsync(ctx, ctx.RequestAborted);
                }
                catch (GatewayAuthException ex)
                {
                    await WriteProblemAsync(ctx, StatusCodes.Status503ServiceUnavailable,
                        "MCP 鉴权配置错误：" + ex.Message);
                    return;
                }

                if (identity is null)
                {
                    await WriteProblemAsync(ctx, StatusCodes.Status401Unauthorized,
                        "缺少或无效的 Authorization: Bearer <API Key 或 JWT>");
                    return;
                }

                ctx.Items[SmartKmMcpTools.IdentityItemKey] = identity;
                await next();
            }));

        return app;
    }

    public static WebApplication MapSmartKmMcp(this WebApplication app, IConfiguration configuration)
    {
        var options = configuration.GetSection(McpOptions.SectionName).Get<McpOptions>() ?? new();
        if (!options.ServerEnabled) return app;

        // 鉴权由上面的中间件完成，独立于 [Authorize]，因此端点标记匿名。
        app.MapMcp(Route).AllowAnonymous();
        return app;
    }

    private static async Task WriteProblemAsync(HttpContext ctx, int status, string detail)
    {
        // 显式设置响应状态码：IProblemDetailsService 只负责写 body，
        // 不会替我们把 HttpContext.Response.StatusCode 改成 ProblemDetails.Status。
        ctx.Response.StatusCode = status;
        var problem = ctx.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problem.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = ctx,
            ProblemDetails = new ProblemDetails
            {
                Status = status,
                Title = status == StatusCodes.Status401Unauthorized ? "未授权" : "服务不可用",
                Detail = detail,
                Type = status == StatusCodes.Status401Unauthorized
                    ? "https://tools.ietf.org/html/rfc9110#section-15.5.2"
                    : "https://tools.ietf.org/html/rfc9110#section-15.6.4"
            }
        });
    }
}
