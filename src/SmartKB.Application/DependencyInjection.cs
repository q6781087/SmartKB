using Microsoft.Extensions.DependencyInjection;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Services;

namespace SmartKB.Application;

public static class DependencyInjection
{
    /// <summary>注册业务服务（原生 DI，Scoped 跟随请求生命周期）</summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<ITokenService, TokenService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IUserService, UserService>();
        services.AddScoped<IRoleService, RoleService>();
        services.AddScoped<IKnowledgeBaseService, KnowledgeBaseService>();
        services.AddScoped<IPermissionService, PermissionService>();
        services.AddScoped<IDocumentService, DocumentService>();
        services.AddScoped<IChatService, ChatService>();
        services.AddScoped<IAiUsageService, AiUsageService>();
        services.AddScoped<IEvalService, EvalService>();
        services.AddScoped<IKbAccessGuard, KbAccessGuard>();
        services.AddScoped<IAuditService, AuditService>();
        services.AddScoped<IAgentToolService, AgentToolService>();
        // 网关鉴权：只做「凭据 → 身份」，Bearer 提取与 JWT 验签留在接入层
        services.AddScoped<IGatewayAuthService, GatewayAuthService>();

        // 运行时配置中心：缓存为 Singleton，服务本身 Scoped（依赖 DbContext）。
        // 先注册 IRagSettingsProvider / ILlmSettingsProvider，AI 层的 TryAddSingleton 不会覆盖它们。
        services.AddSingleton<SettingsCache>();
        services.AddScoped<ModelConfigurationMigration>();
        services.AddScoped<EmbeddingRebuildService>();
        services.AddHostedService<EmbeddingRebuildHost>();
        services.AddScoped<ISettingsService, SettingsService>();
        services.AddScoped<IRagSettingsProvider>(sp => sp.GetRequiredService<ISettingsService>());
        services.AddScoped<ILlmSettingsProvider>(sp => sp.GetRequiredService<ISettingsService>());
        return services;
    }
}
