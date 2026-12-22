using Microsoft.Extensions.Options;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Application.Services;

/// <summary>
/// 网关鉴权服务：只负责「凭据 → 业务身份」这一步。
///
/// 边界（与接入层分工）：
/// - 不读报文、不依赖任何 ASP.NET 宿主类型（HTTP 上下文、claims 主体）：Bearer 头提取在接入层；
/// - 不做 JWT 验签：那是 ASP.NET 认证管道的职责，下沉会把宿主协议拖进内层；
///   本服务只接收已经验签完成的 <see cref="GatewayClaims"/> 并映射成身份；
/// - 不决定 HTTP 状态码：失败只给出"凭据无效"或抛配置错误异常，映射在接入层。
///
/// 因此它可以纯内存单测，覆盖静态 Key 绑定账号、账号缺失、claims 映射等安全关键路径。
/// </summary>
public interface IGatewayAuthService
{
    /// <summary>静态 Key 路径是否具备全部必要条件</summary>
    bool IsConfigured { get; }

    /// <summary>静态 Key 是否匹配（常量时间比对）</summary>
    bool MatchesServiceKey(string? suppliedKey);

    /// <summary>
    /// Key 匹配后解析绑定的服务账号（仅启用账号）。
    /// 账号不存在或已禁用属服务端配置错误，抛 <see cref="GatewayAuthException"/>。
    /// </summary>
    Task<GatewayIdentity> ResolveServiceAccountAsync(CancellationToken ct = default);

    /// <summary>已验签 claims → 调用者身份（纯映射）</summary>
    GatewayIdentity FromVerifiedClaims(GatewayClaims claims);
}

public class GatewayAuthService(
    IOptions<GatewayAuthOptions> options,
    IUserStore users) : IGatewayAuthService
{
    private readonly GatewayAuthOptions _options = options.Value;

    public bool IsConfigured => _options.Configured;

    public bool MatchesServiceKey(string? suppliedKey) =>
        _options.Configured && GatewaySecretComparer.Matches(suppliedKey, _options.ApiKey);

    public async Task<GatewayIdentity> ResolveServiceAccountAsync(CancellationToken ct = default)
    {
        var account = await users.FindActiveByUsernameAsync(_options.ServiceUsername, ct)
            ?? throw new GatewayAuthException("网关服务账号不存在或已禁用，请联系管理员");

        return new GatewayIdentity(account.Id, account.Username, account.IsSystemAdmin());
    }

    public GatewayIdentity FromVerifiedClaims(GatewayClaims claims) =>
        new(claims.UserId, claims.Username ?? "jwt-user", claims.IsAdmin);
}
