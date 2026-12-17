using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using SmartKB.DbMigrator;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddScoped<DatabaseMigrator>();
using var host = builder.Build();
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
try
{
    await host.StartAsync();
    await using var scope = host.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().RunAsync(lifetime.ApplicationStopping);
    return 0;
}
catch (Exception ex)
{
    // 连接异常和配置异常可能携带部署信息。
    host.Services.GetRequiredService<ILogger<DatabaseMigrator>>()
        .LogError("数据库升级失败 ({ErrorType})，SQLSTATE={SqlState}",
            ex.GetType().Name, (ex.GetBaseException() as PostgresException)?.SqlState);
    return 1;
}
finally
{
    await host.StopAsync();
}
