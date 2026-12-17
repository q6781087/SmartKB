using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Services;

public interface IUserService
{
    Task<(List<UserDto> Items, int Total)> GetListAsync(string? keyword, int page, int pageSize);
    Task<UserDto> CreateAsync(CreateUserRequest request);
    Task<UserDto> UpdateAsync(long id, UpdateUserRequest request);
    Task ResetPasswordAsync(long id, string newPassword);
    Task ChangePasswordAsync(long userId, string oldPassword, string newPassword);
}

/// <summary>用户管理（管理员功能）</summary>
public class UserService(IUserStore users, IRoleStore roles) : IUserService
{
    public async Task<(List<UserDto>, int)> GetListAsync(string? keyword, int page, int pageSize)
    {
        var (items, total) = await users.PageAsync(keyword, (page - 1) * pageSize, pageSize);
        return (items.Select(ToDto).ToList(), total);
    }

    public async Task<UserDto> CreateAsync(CreateUserRequest request)
    {
        if (await users.AnyByUsernameAsync(request.Username))
            throw new BusinessRuleException($"用户名 {request.Username} 已存在");
        ValidatePassword(request.Password);

        var rolesOfRequest = await roles.ListByIdsAsync(request.RoleIds);
        var user = new User
        {
            Username = request.Username,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
            DisplayName = request.DisplayName,
            Department = request.Department,
            // admin 角色是唯一真相源，忽略请求里的 IsAdmin（保留该字段仅为兼容旧调用方）
            IsAdmin = rolesOfRequest.HasAdminRole(),
            Roles = rolesOfRequest
        };
        users.Add(user);
        await users.SaveChangesAsync();
        return ToDto(user);
    }

    public async Task<UserDto> UpdateAsync(long id, UpdateUserRequest request)
    {
        var user = await users.FindWithRolesAsync(id)
            ?? throw new BusinessRuleException("用户不存在");

        if (!user.IsActive && !request.IsActive && user.IsSystemAdmin())
            throw new BusinessRuleException("不能禁用管理员账号");

        var rolesOfRequest = await roles.ListByIdsAsync(request.RoleIds);

        user.DisplayName = request.DisplayName;
        user.Department = request.Department;
        user.IsActive = request.IsActive;
        user.IsAdmin = rolesOfRequest.HasAdminRole(); // 与角色同步，忽略请求里的 IsAdmin

        user.Roles.Clear();
        foreach (var role in rolesOfRequest) user.Roles.Add(role);

        await users.SaveChangesAsync();
        return ToDto(user);
    }

    public async Task ResetPasswordAsync(long id, string newPassword)
    {
        ValidatePassword(newPassword);
        var user = await users.FindAsync(id)
            ?? throw new BusinessRuleException("用户不存在");
        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        await users.SaveChangesAsync();
    }

    public async Task ChangePasswordAsync(long userId, string oldPassword, string newPassword)
    {
        ValidatePassword(newPassword);
        var user = await users.FindAsync(userId)
            ?? throw new BusinessRuleException("用户不存在");
        if (!BCrypt.Net.BCrypt.Verify(oldPassword, user.PasswordHash))
            throw new BusinessRuleException("原密码错误");
        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        await users.SaveChangesAsync();
    }

    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8)
            throw new BusinessRuleException("密码长度至少 8 位");
    }

    private static UserDto ToDto(User u) => new(
        u.Id, u.Username, u.DisplayName, u.Department, u.IsSystemAdmin(), u.IsActive, u.CreatedAt,
        u.Roles.Select(r => new RoleDto(r.Id, r.Name, r.Description, r.IsSystem)).ToList());
}
