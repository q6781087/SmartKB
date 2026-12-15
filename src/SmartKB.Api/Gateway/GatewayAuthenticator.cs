using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Auth;
using SmartKB.Application.Services;

namespace SmartKB.Api.Gateway;

/// <summary>
/// 网关鉴权编排。两条路径：
/// 1) 静态服务间 Key（仅环境变量）→ 绑定到配置指定的真实账号，权限完全按该账号算；
/// 2) 现有 JWT → 按登录用户本人算（客户系统已接登录时可直接复用）。
///
/// 本类只负责编排与短路顺序，三项细节各自外置：
/// - 报文解析：<see cref="IBearerTokenReader"/>
/// - 凭据 → 身份：<see cref="IGatewayAuthService"/>（含常量时间比对）
/// - claims 口径：<see cref="JwtClaimMapper"/>；验签仍由 JWT 认证管道完成
/// </summary>
public interface IGatewayAuthenticator
{
    /// <summary>静态 Key 路径是否具备全部必要条件（不满足时网关整体返回 503）</summary>
    bool IsReady { get; }

    Task<GatewayIdentity?> AuthenticateAsync(HttpContext http, CancellationToken ct);
}

public class GatewayAuthenticator(
    IGatewayAuthService auth,
    IBearerTokenReader tokens,
    ILogger<GatewayAuthenticator> logger) : IGatewayAuthenticator
{
    public bool IsReady => auth.IsConfigured;

    public async Task<GatewayIdentity?> AuthenticateAsync(HttpContext http, CancellationToken ct)
    {
        var supplied = tokens.Read(http.Request.Headers.Authorization.ToString());
        if (string.IsNullOrEmpty(supplied)) return null;

        // ---------- 路径 1：静态服务间 Key ----------
        if (auth.MatchesServiceKey(supplied))
        {
            try
            {
                return await auth.ResolveServiceAccountAsync(ct);
            }
            catch (GatewayAuthException ex)
            {
                // 配置错误必须留在日志里：调用方只会看到 503，排障要从这里入手
                logger.LogError(ex, "网关鉴权配置错误：静态 Key 绑定的服务账号不可用");
                throw;
            }
        }

        // ---------- 路径 2：复用现有 JwtBearer 校验参数，不重复实现签名验证 ----------
        var result = await http.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        if (!result.Succeeded) return null;

        var claims = JwtClaimMapper.Map(result.Principal);
        return claims is null ? null : auth.FromVerifiedClaims(claims);
    }
}
