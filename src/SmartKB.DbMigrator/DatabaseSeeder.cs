using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.DbMigrator;

internal static class DatabaseSeeder
{
    internal static async Task SeedAsync(SmartKbDbContext db, string? password, CancellationToken ct)
    {
        var roles = await db.Roles.ToListAsync(ct);
        if (roles.Count == 0)
        {
            roles.AddRange([
                new Role { Name = "admin", Description = "系统管理员", IsSystem = true },
                new Role { Name = "kb_manager", Description = "知识库管理员", IsSystem = true },
                new Role { Name = "user", Description = "普通用户", IsSystem = true }
            ]);
            db.Roles.AddRange(roles);
        }

        var users = await db.Users.Include(u => u.Roles).ToListAsync(ct);
        if (users.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException("首次初始化需要 SmartKB:AdminInitialPassword。");
            db.Users.Add(new User
            {
                Username = "admin",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                DisplayName = "系统管理员",
                IsAdmin = true,
                Roles = [roles.Single(r => r.Name == "admin")]
            });
        }

        foreach (var user in users)
            user.IsAdmin = user.Roles.HasAdminRole();
        await db.SaveChangesAsync(ct);
    }
}
