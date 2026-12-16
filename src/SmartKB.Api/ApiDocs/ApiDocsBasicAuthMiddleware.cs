using System.Security.Cryptography;
using System.Text;

namespace SmartKB.Api.ApiDocs;

/// <summary>
/// /openapi 与 /scalar 的 HTTP Basic 鉴权，只在 ApiDocs:Enabled=true 时挂载。
///
/// 前缀匹配不区分大小写（与 ASP.NET Core 路由一致），防止用 /Scalar 之类的大小写绕过。
/// 用户名与密码都用 SHA-256 + 固定时长比较，避免按字符逐位爆破。
/// </summary>
public sealed class ApiDocsBasicAuthMiddleware(RequestDelegate next, ApiDocsOptions options)
{
    private const string Realm = "SmartKB API Docs";

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsDocsPath(context.Request.Path) || TryAuthenticate(context.Request.Headers.Authorization))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = $"Basic realm=\"{Realm}\", charset=\"UTF-8\"";
    }

    private static bool IsDocsPath(PathString path) =>
        path.StartsWithSegments("/openapi", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/scalar", StringComparison.OrdinalIgnoreCase);

    private bool TryAuthenticate(string? header)
    {
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(header["Basic ".Length..].Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var decoded = Encoding.UTF8.GetString(raw);
        var colon = decoded.IndexOf(':');
        if (colon < 0) return false;

        var username = decoded[..colon];
        var password = decoded[(colon + 1)..];
        return FixedEquals(username, options.Username) & FixedEquals(password, options.Password);
    }

    private static bool FixedEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(left)),
            SHA256.HashData(Encoding.UTF8.GetBytes(right)));
}
