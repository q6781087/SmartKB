using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>用户与用户-角色关系的 EF Core 实现</summary>
public sealed class UserStore(SmartKbDbContext db) : StoreBase(db), IUserStore
{
    public async Task<(List<User> Items, int Total)> PageAsync(
        string? keyword, int skip, int take, CancellationToken ct = default)
    {
        var query = Db.Users.Include(u => u.Roles).AsNoTracking();
        if (!string.IsNullOrWhiteSpace(keyword))
            query = query.Where(u => u.Username.Contains(keyword) || u.DisplayName.Contains(keyword));

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderBy(u => u.Id)
            .Skip(skip).Take(take)
            .ToListAsync(ct);

        return (items, total);
    }

    public async Task<User?> FindAsync(long id, CancellationToken ct = default) =>
        await Db.Users.FindAsync([id], ct);

    public Task<User?> FindWithRolesAsync(long id, bool tracking = true, CancellationToken ct = default)
    {
        var query = tracking ? Db.Users : Db.Users.AsNoTracking();
        return query.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Id == id, ct);
    }

    public Task<User?> FindByUsernameAsync(
        string username, bool withRoles = false, CancellationToken ct = default)
    {
        IQueryable<User> query = Db.Users;
        if (withRoles) query = query.Include(u => u.Roles);
        return query.FirstOrDefaultAsync(u => u.Username == username, ct);
    }

    public Task<User?> FindActiveByUsernameAsync(string username, CancellationToken ct = default) =>
        Db.Users.AsNoTracking()
            .Include(u => u.Roles)
            .FirstOrDefaultAsync(u => u.Username == username && u.IsActive, ct);

    public Task<bool> AnyByUsernameAsync(string username, CancellationToken ct = default) =>
        Db.Users.AnyAsync(u => u.Username == username, ct);

    public Task<List<User>> ListByIdsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default) =>
        Db.Users.Where(u => ids.Contains(u.Id)).ToListAsync(ct);

    public async Task<List<long>> ListExistingIdsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default) =>
        await Db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct);

    public Task<List<User>> ListGrantOptionsAsync(int take, CancellationToken ct = default) =>
        Db.Users.AsNoTracking()
            .Where(u => u.IsActive)
            .OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
            .Take(take)
            .ToListAsync(ct);

    public async Task<List<long>> ListRoleIdsAsync(long userId, CancellationToken ct = default) =>
        await Db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .SelectMany(u => u.Roles.Select(r => r.Id))
            .ToListAsync(ct);

    public void Add(User user) => Db.Users.Add(user);

    public Task LoadRolesAsync(User user, CancellationToken ct = default) =>
        Db.Entry(user).Collection(u => u.Roles).LoadAsync(ct);
}

/// <summary>角色的 EF Core 实现</summary>
public sealed class RoleStore(SmartKbDbContext db) : StoreBase(db), IRoleStore
{
    public Task<List<Role>> ListAsync(CancellationToken ct = default) =>
        Db.Roles.AsNoTracking().ToListAsync(ct);

    public Task<List<Role>> ListGrantOptionsAsync(CancellationToken ct = default) =>
        Db.Roles.AsNoTracking()
            .OrderBy(r => r.Name).ThenBy(r => r.Id)
            .ToListAsync(ct);

    public Task<List<Role>> ListByIdsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default) =>
        Db.Roles.Where(r => ids.Contains(r.Id)).ToListAsync(ct);

    public async Task<List<long>> ListExistingIdsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default) =>
        await Db.Roles.AsNoTracking()
            .Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct);

    public async Task<Role?> FindAsync(long id, CancellationToken ct = default) =>
        await Db.Roles.FindAsync([id], ct);

    public Task<Role?> FindByNameAsync(string name, CancellationToken ct = default) =>
        Db.Roles.FirstOrDefaultAsync(r => r.Name == name, ct);

    public Task<Role?> FindWithUsersAsync(long id, CancellationToken ct = default) =>
        Db.Roles.Include(r => r.Users).FirstOrDefaultAsync(r => r.Id == id, ct);

    public Task<bool> AnyByNameAsync(string name, CancellationToken ct = default) =>
        Db.Roles.AnyAsync(r => r.Name == name, ct);

    public void Add(Role role) => Db.Roles.Add(role);

    public void Remove(Role role) => Db.Roles.Remove(role);
}
