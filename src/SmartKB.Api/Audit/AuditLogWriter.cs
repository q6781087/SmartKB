using SmartKB.Application.Services;

namespace SmartKB.Api.Audit;

/// <summary>审计落库的唯一出口：任何管道形态（MVC 过滤器 / 端点过滤器 / 未来的后台任务）都走这里</summary>
public interface IAuditLogWriter
{
    Task WriteAsync(AuditLogEntry entry, CancellationToken ct = default);
}

/// <summary>
/// 审计落库实现。两个刻意的取舍：
/// - 用独立 DI scope：与业务请求的 DbContext 状态隔离，业务事务回滚不影响审计记录。
/// - 用 <see cref="CancellationToken.None"/> 而非 RequestAborted：请求结束后 token 可能已取消，
///   但审计仍然要落库；审计本身失败只记日志，绝不拖垮业务请求。
/// </summary>
public sealed class AuditLogWriter(IServiceScopeFactory scopeFactory, ILogger<AuditLogWriter> logger)
    : IAuditLogWriter
{
    public async Task WriteAsync(AuditLogEntry entry, CancellationToken ct = default)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
            await audit.RecordAsync(entry.ToEntity(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "审计日志落库失败（action={Action}）", entry.Action);
        }
    }
}
