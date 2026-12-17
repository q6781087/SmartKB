using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using SmartKB.Infrastructure;

namespace SmartKB.Migrations;

public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<SmartKbDbContext>
{
    public SmartKbDbContext CreateDbContext(string[] args)
    {
        // 无连接串时仍可离线生成迁移和 SQL，禁止意外连接默认数据库。
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default")
            ?? Environment.GetEnvironmentVariable("SMARTKB_CONNECTION") ?? "Host=design-time.invalid;Database=smartkb;Timeout=1";
        return new SmartKbDbContext(DatabaseMigrator.Options(connection));
    }
}
