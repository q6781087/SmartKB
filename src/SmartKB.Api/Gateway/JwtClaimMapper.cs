using System.Security.Claims;
using SmartKB.Abstractions.Auth;

namespace SmartKB.Api.Gateway;

/// <summary>
/// 把已验签的 <see cref="ClaimsPrincipal"/> 翻译成内层认识的中性 claims。
///
/// 只做 claims 口径解析（用户标识取哪个、管理员怎么判定），不验签、不查库；
/// 因此身份口径的调整只影响这一个文件。无法取出用户标识时返回 null。
/// </summary>
public static class JwtClaimMapper
{
    /// <summary>
    /// 用户标识优先取 <see cref="ClaimTypes.NameIdentifier"/>，兼容旧 token 的 sub。
    /// 管理员判定复用控制器的同一口径（<c>ClaimsExtensions.IsAdmin</c>），
    /// 避免网关与 [Authorize(Roles="admin")] 出现错配。
    /// </summary>
    public static GatewayClaims? Map(ClaimsPrincipal? principal)
    {
        if (principal is null) return null;

        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirstValue("sub");
        if (!long.TryParse(rawId, out var userId)) return null;

        return new GatewayClaims(userId, principal.Identity?.Name, principal.IsAdmin());
    }
}
