namespace SmartKB.Api.Gateway;

/// <summary>
/// 从 Authorization 头取 Bearer 凭据原文。
///
/// 只做报文解析，不判断凭据是否有效、不碰数据库、不碰密码学 —— 入参是裸字符串，
/// 因此可以脱离 HttpContext 单测。
/// </summary>
public interface IBearerTokenReader
{
    /// <summary>取 Bearer 后面的原文；头为空或不是 Bearer 方案时返回 null</summary>
    string? Read(string? authorizationHeader);
}

public sealed class AuthorizationHeaderBearerReader : IBearerTokenReader
{
    private const string Scheme = "Bearer ";

    public string? Read(string? authorizationHeader)
    {
        if (string.IsNullOrEmpty(authorizationHeader)) return null;

        return authorizationHeader.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            ? authorizationHeader[Scheme.Length..].Trim()
            : null;
    }
}
