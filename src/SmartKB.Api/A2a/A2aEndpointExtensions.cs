using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.Api.Gateway;

namespace SmartKB.Api.A2a;

/// <summary>
/// A2A Server（v1.0，JSON-RPC 绑定）最小落地，默认关闭。
/// - /.well-known/agent-card.json：公开卡片，匿名可读，只声明协议级技能，绝不含知识库清单；
/// - POST /a2a：复用 IGatewayAuthenticator（静态服务间 Key 或 JWT），每个请求独立鉴权、独立算范围；
///   - GetExtendedAgentCard：认证后返回含该身份可见知识库的扩展卡片；
///   - SendMessage：单轮检索问答，范围完全由身份决定，请求无权扩大。
///
/// 刻意不引 prerelease 的 A2A SDK：本篇的落点是"静态声明与动态权限的矛盾"，
/// 用规范自带的 extendedAgentCard 机制即可讲清并落地，不为一个端点引入整条任务状态机依赖。
/// 声明的 capabilities（streaming=false、pushNotifications=false）与实际实现严格一致。
/// </summary>
public static class A2aEndpointExtensions
{
    private const string WellKnownRoute = "/.well-known/agent-card.json";
    private const string RpcRoute = "/a2a";
    internal const string IdentityItemKey = "SmartKB.A2aIdentity";

    public static WebApplication UseSmartKmA2a(this WebApplication app, IConfiguration configuration)
    {
        var options = configuration.GetSection(A2aOptions.SectionName).Get<A2aOptions>() ?? new();
        if (!options.ServerEnabled) return app;

        app.UseWhen(
            ctx => ctx.Request.Path.StartsWithSegments(RpcRoute),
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
                        "A2A 鉴权配置错误：" + ex.Message);
                    return;
                }

                if (identity is null)
                {
                    await WriteProblemAsync(ctx, StatusCodes.Status401Unauthorized,
                        "缺少或无效的 Authorization: Bearer <API Key 或 JWT>");
                    return;
                }

                ctx.Items[IdentityItemKey] = identity;
                await next();
            }));

        return app;
    }

    public static WebApplication MapSmartKmA2a(this WebApplication app, IConfiguration configuration)
    {
        var options = configuration.GetSection(A2aOptions.SectionName).Get<A2aOptions>() ?? new();
        if (!options.ServerEnabled) return app;

        // 公开卡片：匿名可读，Cache-Control 遵循规范缓存建议
        app.MapGet(WellKnownRoute, (HttpContext http) =>
        {
            var baseUrl = AgentCardBuilder.ResolveBaseUrl(options, http);
            http.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Text(AgentCardBuilder.BuildPublicCard(options, baseUrl), "application/json");
        }).AllowAnonymous();

        // JSON-RPC 2.0 端点：鉴权已由 UseSmartKmA2a 完成，端点标记匿名
        app.MapPost(RpcRoute, async (HttpContext http, CancellationToken ct) =>
        {
            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            }
            catch (JsonException)
            {
                return Results.Json(RpcError(null, -32700, "Invalid JSON payload"),
                    contentType: "application/json");
            }

            using (doc)
            {
                var root = doc.RootElement;
                var id = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : (JsonElement?)null;
                var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;

                if (root.TryGetProperty("jsonrpc", out var v) &&
                    v.ValueKind == JsonValueKind.String && v.GetString() != "2.0")
                    return Results.Json(RpcError(id, -32600, "Invalid Request: jsonrpc must be 2.0"));

                var identity = http.Items[IdentityItemKey] as GatewayIdentity;
                if (identity is null)
                    return Results.Json(RpcError(id, -32601, "Method not found")); // 正常不会走到

                return method switch
                {
                    "GetExtendedAgentCard" => await HandleExtendedCardAsync(http, options, identity, id, ct),
                    "SendMessage" => await HandleSendMessageAsync(http, identity, root, id, ct),
                    _ => Results.Json(RpcError(id, -32601, "Method not found"))
                };
            }
        }).AllowAnonymous();

        return app;
    }

    private static async Task<IResult> HandleExtendedCardAsync(
        HttpContext http, A2aOptions options, GatewayIdentity identity, JsonElement? id, CancellationToken ct)
    {
        var runtime = http.RequestServices.GetRequiredService<IA2aAgentRuntime>();
        var (_, briefs, isAdmin) = await runtime.ResolveScopeAsync(identity, ct);
        var baseUrl = AgentCardBuilder.ResolveBaseUrl(options, http);
        var json = AgentCardBuilder.BuildExtendedCard(options, baseUrl, briefs, isAdmin);
        return Results.Json(RpcResult(id, JsonNode.Parse(json)));
    }

    private static async Task<IResult> HandleSendMessageAsync(
        HttpContext http, GatewayIdentity identity, JsonElement root, JsonElement? id, CancellationToken ct)
    {
        // 从 params.message.parts[].text 取出问题；只认 text，不执行任何工具或文件引用
        var question = ExtractQuestion(root);
        if (string.IsNullOrWhiteSpace(question))
            return Results.Json(RpcError(id, -32602, "Invalid params: message.parts 需要至少一个 text part"));

        var runtime = http.RequestServices.GetRequiredService<IA2aAgentRuntime>();
        // 范围完全由身份决定：不接受 params 传入 kb_id 扩大范围
        var (accessible, _, _) = await runtime.ResolveScopeAsync(identity, ct);

        string answer;
        try
        {
            answer = await runtime.AnswerAsync(identity, accessible, question, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var logger = http.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("SmartKB.Api.A2a");
            logger.LogWarning(ex, "A2A SendMessage 检索失败 UserId={UserId}", identity.UserId);
            return Results.Json(RpcError(id, -32603, "Internal error: 检索失败，请稍后重试"));
        }

        var message = new Dictionary<string, object?>
        {
            ["messageId"] = Guid.NewGuid().ToString(),
            ["contextId"] = Guid.NewGuid().ToString(),
            ["role"] = "ROLE_AGENT",
            ["parts"] = new object[] { new Dictionary<string, object?> { ["text"] = answer } }
        };
        return Results.Json(RpcResult(id, new Dictionary<string, object?> { ["message"] = message }));
    }

    private static string? ExtractQuestion(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        if (!p.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) return null;
        if (!msg.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return null;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                return t.GetString();
        }
        return null;
    }

    private static Dictionary<string, object?> RpcResult(JsonElement? id, object? result) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result
    };

    private static Dictionary<string, object?> RpcError(JsonElement? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id,
        ["error"] = new Dictionary<string, object?> { ["code"] = code, ["message"] = message }
    };

    private static async Task WriteProblemAsync(HttpContext ctx, int status, string detail)
    {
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
