using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SmartKB.Application.Common;

namespace SmartKB.Api.Audit;

/// <summary>
/// 审计记录的字段推导规则：全部是纯函数，便于单测覆盖"状态码推断"这类易错点。
///
/// 只记元数据（谁、何时、什么动作、状态码、耗时、IP/UA），**不读请求体**——
/// 密码、ApiKey、文档正文绝不进审计表；GET 不记，避免文档状态轮询刷出海量噪音。
/// </summary>
public static class AuditLogEntryFactory
{
    private static readonly HashSet<string> WriteMethods =
        new(StringComparer.OrdinalIgnoreCase) { "POST", "PUT", "PATCH", "DELETE" };

    private static readonly Dictionary<string, string> ActionMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["POST /api/auth/login"] = "login",
            ["POST /api/auth/change-password"] = "change_password",
            ["POST /api/users"] = "create_user",
            ["PUT /api/users/{id}"] = "update_user",
            ["PUT /api/users/{id}/password"] = "reset_password",
            ["POST /api/roles"] = "create_role",
            ["DELETE /api/roles/{id}"] = "delete_role",
            ["POST /api/kbs"] = "create_kb",
            ["PUT /api/kbs/{id}"] = "update_kb",
            ["DELETE /api/kbs/{id}"] = "delete_kb",
            ["POST /api/kbs/{id}/documents"] = "upload_document",
            ["POST /api/kbs/{id}/documents/{id}/retry"] = "retry_document",
            ["PUT /api/kbs/{id}/documents/{id}/grants"] = "set_document_grants",
            ["DELETE /api/kbs/{id}/documents/{id}"] = "delete_document",
            ["POST /api/kbs/permissions"] = "grant_permission",
            ["DELETE /api/kbs/permissions/{id}"] = "revoke_permission",
            ["POST /api/chats"] = "create_session",
            ["DELETE /api/chats/{id}"] = "delete_session",
            ["POST /api/eval/cases"] = "upsert_eval_case",
            ["DELETE /api/eval/cases/{id}"] = "delete_eval_case",
            ["POST /api/eval/runs"] = "run_eval",
            ["PUT /api/settings"] = "update_settings",
            ["POST /api/settings/reset"] = "reset_settings",
            ["POST /api/settings/models/test"] = "test_model",
            ["POST /api/settings/models/rebuild"] = "rebuild_embedding",
            ["POST /api/settings/models/cancel"] = "cancel_embedding_rebuild",
            ["POST /api/agent-tools"] = "create_tool",
            ["PUT /api/agent-tools/{id}"] = "update_tool",
            ["DELETE /api/agent-tools/{id}"] = "delete_tool",
            ["PATCH /api/agent-tools/{id}/enabled"] = "toggle_tool",
            ["POST /api/agent-tools/test"] = "test_tool",
            ["PUT /api/agent-tools/{id}/grants"] = "set_tool_grants"
        };

    /// <summary>只有 /api 下的写操作才进审计</summary>
    public static bool ShouldRecord(HttpRequest request) =>
        WriteMethods.Contains(request.Method) && request.Path.StartsWithSegments("/api");

    /// <summary>
    /// 组装一条审计记录。
    /// </summary>
    /// <param name="loginUsernameHint">
    /// 登录请求在过滤器阶段尚未认证，<c>HttpContext.User</c> 为空，只能从已绑定的请求参数取用户名
    /// （只取用户名，不碰密码）。
    /// </param>
    /// <param name="result">handler 返回值。未执行前 <c>Response.StatusCode</c> 恒为 200，状态码必须从它上面读。</param>
    /// <param name="exception">
    /// 未被管道处理的异常。注意：本项目的业务异常由 Program.cs 的中间件统一转换，
    /// 异常会穿透过滤器（不会被此处捕获），因此实际恒为 null；保留参数是为了适配未来
    /// 引入 exception filter 的情形，行为与迁移前一致。
    /// </param>
    public static AuditLogEntry Create(
        HttpContext http, string? loginUsernameHint, object? result, Exception? exception, TimeSpan elapsed)
    {
        var request = http.Request;
        var path = request.Path.Value ?? string.Empty;
        var forwarded = request.Headers["X-Forwarded-For"].FirstOrDefault();
        var ip = forwarded?.Split(',')[0].Trim()
                 ?? http.Connection.RemoteIpAddress?.ToString()
                 ?? string.Empty;

        long? userId = null;
        if (http.User.Identity?.IsAuthenticated == true)
        {
            try { userId = http.User.GetUserId(); }
            catch (UnauthorizedAccessException) { /* token 无有效用户标识时不阻断 */ }
        }

        return new AuditLogEntry(
            UserId: userId,
            UserName: Truncate(ResolveUserName(http, loginUsernameHint), 128),
            Category: ResolveCategory(path),
            Action: Truncate(ResolveAction(request.Method, path), 64) ?? string.Empty,
            Method: request.Method,
            Path: Truncate(path + request.QueryString, 256) ?? string.Empty,
            StatusCode: ResolveStatus(exception, result, http.Response.StatusCode),
            DurationMs: (int)elapsed.TotalMilliseconds,
            IpAddress: Truncate(ip, 64),
            UserAgent: Truncate(request.Headers.UserAgent.ToString(), 256),
            ErrorMessage: Truncate(exception?.Message, 500));
    }

    /// <summary>
    /// 推断本次请求最终的状态码。
    /// 关键点：过滤器执行阶段 Result 还没被执行，Response.StatusCode 通常仍是 200，
    /// 所以 Forbid() / Unauthorized() / 带状态码的 ObjectResult 必须从 Result 上读，
    /// 否则所有 403 都会被审计误记成"成功"。
    /// 同时支持 MVC 的 <see cref="IActionResult"/> 与 Minimal API 的 <see cref="IResult"/>。
    /// </summary>
    public static int ResolveStatus(Exception? exception, object? result, int responseStatus)
    {
        if (exception is not null)
            return exception switch
            {
                ForbiddenException => StatusCodes.Status403Forbidden,
                BusinessRuleException => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status500InternalServerError
            };

        return result switch
        {
            // ---------- MVC ----------
            ForbidResult => StatusCodes.Status403Forbidden,
            UnauthorizedResult => StatusCodes.Status401Unauthorized,
            ObjectResult { StatusCode: { } code } => code,
            StatusCodeResult s => s.StatusCode,
            // ---------- Minimal API ----------
            IStatusCodeHttpResult { StatusCode: { } httpCode } => httpCode,
            _ => responseStatus
        };
    }

    private static string? ResolveUserName(HttpContext http, string? loginUsernameHint)
    {
        if (http.User.Identity?.IsAuthenticated == true)
            return http.User.Identity?.Name
                   ?? http.User.FindFirst("displayName")?.Value
                   ?? "已认证用户";

        return loginUsernameHint;
    }

    private static string ResolveCategory(string path)
    {
        if (path.Contains("/documents", StringComparison.OrdinalIgnoreCase)) return "documents";
        if (path.Contains("/permissions", StringComparison.OrdinalIgnoreCase)) return "permissions";
        if (path.StartsWith("/api/auth", StringComparison.OrdinalIgnoreCase)) return "auth";
        if (path.StartsWith("/api/users", StringComparison.OrdinalIgnoreCase)) return "users";
        if (path.StartsWith("/api/roles", StringComparison.OrdinalIgnoreCase)) return "roles";
        if (path.StartsWith("/api/kbs", StringComparison.OrdinalIgnoreCase)) return "kbs";
        if (path.StartsWith("/api/eval", StringComparison.OrdinalIgnoreCase)) return "eval";
        if (path.StartsWith("/api/settings", StringComparison.OrdinalIgnoreCase)) return "settings";
        if (path.StartsWith("/api/agent-tools", StringComparison.OrdinalIgnoreCase)) return "tools";
        if (path.StartsWith("/api/chats", StringComparison.OrdinalIgnoreCase)) return "chats";
        return "other";
    }

    /// <summary>路径中的数字 ID 归一化后再查语义映射，未命中则回退为可读的 "METHOD path"</summary>
    private static string ResolveAction(string method, string path)
    {
        var normalized = string.Join("/",
            path.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(seg => long.TryParse(seg, out _) ? "{id}" : seg));
        normalized = "/" + normalized;
        var key = $"{method} {normalized}";
        return ActionMap.TryGetValue(key, out var action) ? action : key;
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= max ? value : value[..max];
}
