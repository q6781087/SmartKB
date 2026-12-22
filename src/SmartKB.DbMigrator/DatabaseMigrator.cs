using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Services;
using SmartKB.Infrastructure;
using SmartKB.Infrastructure.Persistence;

namespace SmartKB.DbMigrator;

public sealed class DatabaseMigrator(IConfiguration configuration, ILogger<DatabaseMigrator> logger)
{
    public static DbContextOptions<SmartKbDbContext> Options(string connection)
    {
        var options = new DbContextOptionsBuilder<SmartKbDbContext>();
        Infrastructure.DependencyInjection.ConfigureDatabase(options, connection,
            typeof(DatabaseMigrator).Assembly.GetName().Name);
        return options.Options;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        logger.LogInformation("检查 ConnectionStrings:Default 并等待迁移锁");
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("缺少 ConnectionStrings:Default。");

        // EF 的迁移锁不覆盖种子和旧配置导入。独立非池化会话关闭时自动释放整段升级锁。
        // 锁键沿用原值，确保新旧版本共用同一把锁。
        var session = new NpgsqlConnectionStringBuilder(connection) { Pooling = false, Multiplexing = false };
        await using var guard = new NpgsqlConnection(session.ConnectionString);
        await guard.OpenAsync(ct);
        await using var acquire = new NpgsqlCommand(
            "SELECT pg_advisory_lock(hashtextextended('SmartKB.Migrations', 0))", guard)
            { CommandTimeout = 300 };
        await acquire.ExecuteNonQueryAsync(ct);

        await using var db = new SmartKbDbContext(Options(connection));
        logger.LogInformation("应用 EF Core 迁移");
        await db.Database.MigrateAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        try { await ((NpgsqlConnection)db.Database.GetDbConnection()).ReloadTypesAsync(ct); }
        finally { await db.Database.CloseConnectionAsync(); }

        logger.LogInformation("初始化系统角色和管理员，空库需要 SmartKB:AdminInitialPassword");
        await DatabaseSeeder.SeedAsync(db, configuration["SmartKB:AdminInitialPassword"], ct);
        logger.LogInformation("导入缺失的模型配置");
        var baseline = configuration.GetSection("Llm").Get<LlmOptions>() ?? new();
        var settings = new SettingsStore(db);
        await new ModelConfigurationMigration(settings, baseline, configuration).RunAsync(ct);
        if (!await ModelConfiguration.IsInitializedAsync(settings, ct))
            throw new InvalidOperationException("模型配置初始化未完成。");
        if ((await db.Database.GetPendingMigrationsAsync(ct)).Any())
            throw new InvalidOperationException("仍有未应用的迁移。");
        logger.LogInformation("数据库升级完成");
    }
}
