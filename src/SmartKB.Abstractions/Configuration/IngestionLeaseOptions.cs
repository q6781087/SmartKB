namespace SmartKB.Abstractions.Configuration;

/// <summary>
/// 数据库队列（Database 模式）的租约与恢复参数。
/// 解析耗时受文档大小、OCR、嵌入网络影响，租约须明显长于单文档正常入库时长，
/// 并由处理中的实例周期性续租；恢复扫描负责把租约过期的僵尸文档重新放回队列。
/// </summary>
public sealed class IngestionLeaseOptions
{
    public const string SectionName = "SmartKB:IngestionLease";

    /// <summary>单次认领/续租的租约时长（秒），默认 600（10 分钟）</summary>
    public int LeaseSeconds { get; set; } = 600;

    /// <summary>过期 Parsing 文档的恢复扫描间隔（秒），默认 30</summary>
    public int RecoveryIntervalSeconds { get; set; } = 30;

    public const int LeaseSecondsMin = 30;
    public const int LeaseSecondsMax = 3600;
    public const int RecoveryIntervalSecondsMin = 5;
    public const int RecoveryIntervalSecondsMax = 600;

    /// <summary>续租间隔取租约的三分之一（至少 1 秒），保证过期前有多次续租机会</summary>
    public TimeSpan RenewInterval => TimeSpan.FromSeconds(Math.Max(1, LeaseSeconds / 3));
}
