using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartKB.Abstractions.Persistence;
using SmartKB.Infrastructure.Persistence;

namespace SmartKB.Infrastructure;

public static class DependencyInjection
{
    public static void ConfigureDatabase(DbContextOptionsBuilder options, string connectionString,
        string? migrationsAssembly = null) =>
        options.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.UseVector();
            if (migrationsAssembly != null) npgsql.MigrationsAssembly(migrationsAssembly);
        });

    /// <summary>注册数据层：DbContext(Npgsql)</summary>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("缺少连接串 ConnectionStrings:Default");

        services.AddDbContext<SmartKbDbContext>(opt => ConfigureDatabase(opt, connectionString));

        // 数据访问端口实现：全部 Scoped，与 DbContext 同生命周期，
        // 因此同一作用域内多个 Store 共享同一工作单元。
        services.AddScoped<IUserStore, UserStore>();
        services.AddScoped<IRoleStore, RoleStore>();
        services.AddScoped<IKnowledgeBaseStore, KnowledgeBaseStore>();
        services.AddScoped<IDocumentStore, DocumentStore>();
        services.AddScoped<IPermissionStore, PermissionStore>();
        services.AddScoped<IChatStore, ChatStore>();
        services.AddScoped<ISettingsStore, SettingsStore>();
        services.AddScoped<IAgentToolStore, AgentToolStore>();
        services.AddScoped<IAuditStore, AuditStore>();
        services.AddScoped<IAiUsageStore, AiUsageStore>();
        services.AddScoped<ICostStore, CostStore>();
        services.AddScoped<IEvalStore, EvalStore>();
        services.AddScoped<IEmbeddingRebuildStore, EmbeddingRebuildStore>();
        services.AddScoped<IDbHealthProbe, DbHealthProbe>();
        services.AddScoped<IDocumentQueueStore, DocumentQueueStore>();
        services.AddScoped<IIngestionStore, IngestionStore>();
        services.AddScoped<IRetrievalStore, RetrievalStore>();
        services.AddScoped<ILedgerStore, LedgerStore>();

        return services;
    }
}
