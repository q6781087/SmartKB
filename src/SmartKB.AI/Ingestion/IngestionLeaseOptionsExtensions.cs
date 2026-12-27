using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Configuration;

namespace SmartKB.AI.Ingestion;

/// <summary>从配置读取并钳制租约参数，避免异常配置把恢复/续租变成忙等或永不触发。</summary>
public static class IngestionLeaseOptionsExtensions
{
    public static IngestionLeaseOptions ResolveIngestionLease(this IConfiguration configuration)
    {
        var section = configuration.GetSection(IngestionLeaseOptions.SectionName);
        var lease = section.GetValue<int?>("LeaseSeconds");
        var interval = section.GetValue<int?>("RecoveryIntervalSeconds");
        return new IngestionLeaseOptions
        {
            LeaseSeconds = Math.Clamp(lease ?? 600,
                IngestionLeaseOptions.LeaseSecondsMin, IngestionLeaseOptions.LeaseSecondsMax),
            RecoveryIntervalSeconds = Math.Clamp(interval ?? 30,
                IngestionLeaseOptions.RecoveryIntervalSecondsMin,
                IngestionLeaseOptions.RecoveryIntervalSecondsMax)
        };
    }
}
