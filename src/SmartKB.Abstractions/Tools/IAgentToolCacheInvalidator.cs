namespace SmartKB.Abstractions.Tools;

/// <summary>
/// 工具注册表缓存失效端口。
/// 业务层在工具增删改或授权变更后只需通知缓存失效，不关心注册表如何装载与过滤，
/// 故只依赖这一最小能力面（接口隔离）。
/// </summary>
public interface IAgentToolCacheInvalidator
{
    /// <summary>后台增删改（含授权变更）后主动失效，避免等 TTL</summary>
    void Invalidate();
}
