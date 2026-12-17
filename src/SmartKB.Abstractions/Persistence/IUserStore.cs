using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

/// <summary>用户与用户-角色关系的持久化端口</summary>
public interface IUserStore : IStore
{
    /// <summary>关键词分页查询（含角色），返回当页实体与总数</summary>
    Task<(List<User> Items, int Total)> PageAsync(
        string? keyword, int skip, int take, CancellationToken ct = default);

    /// <summary>按主键取用户（跟踪实体；已跟踪时直接返回缓存实例）</summary>
    Task<User?> FindAsync(long id, CancellationToken ct = default);

    /// <summary>按主键取用户，可选是否加载角色；tracking=false 时不做变更跟踪</summary>
    Task<User?> FindWithRolesAsync(long id, bool tracking = true, CancellationToken ct = default);

    /// <summary>按用户名取用户，可选是否加载角色</summary>
    Task<User?> FindByUsernameAsync(string username, bool withRoles = false, CancellationToken ct = default);

    /// <summary>按用户名取启用账号（含角色）；不存在或已禁用返回 null</summary>
    Task<User?> FindActiveByUsernameAsync(string username, CancellationToken ct = default);

    Task<bool> AnyByUsernameAsync(string username, CancellationToken ct = default);

    /// <summary>按主键集合取用户（跟踪实体）</summary>
    Task<List<User>> ListByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default);

    /// <summary>按主键集合取真实存在的用户 Id（用于授权前的 dangling 校验）</summary>
    Task<List<long>> ListExistingIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default);

    /// <summary>授权候选用户：仅启用账号，按显示名排序，最多 take 条</summary>
    Task<List<User>> ListGrantOptionsAsync(int take, CancellationToken ct = default);

    /// <summary>用户所属角色 Id 集合</summary>
    Task<List<long>> ListRoleIdsAsync(long userId, CancellationToken ct = default);

    void Add(User user);

    /// <summary>显式加载用户的角色集合（自动开通账号后需要拿到最新角色）</summary>
    Task LoadRolesAsync(User user, CancellationToken ct = default);
}

/// <summary>角色持久化端口</summary>
public interface IRoleStore : IStore
{
    /// <summary>全部角色（不跟踪，无排序，与改造前一致）</summary>
    Task<List<Role>> ListAsync(CancellationToken ct = default);

    /// <summary>授权候选角色：按名称排序（不跟踪）</summary>
    Task<List<Role>> ListGrantOptionsAsync(CancellationToken ct = default);

    /// <summary>按主键取角色（跟踪实体，用于绑定到用户）</summary>
    Task<List<Role>> ListByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default);

    /// <summary>按主键集合取真实存在的角色 Id</summary>
    Task<List<long>> ListExistingIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default);

    Task<Role?> FindAsync(long id, CancellationToken ct = default);

    Task<Role?> FindByNameAsync(string name, CancellationToken ct = default);

    /// <summary>按主键取角色并加载其用户（删除前校验仍有绑定的场景）</summary>
    Task<Role?> FindWithUsersAsync(long id, CancellationToken ct = default);

    Task<bool> AnyByNameAsync(string name, CancellationToken ct = default);

    void Add(Role role);

    void Remove(Role role);
}
