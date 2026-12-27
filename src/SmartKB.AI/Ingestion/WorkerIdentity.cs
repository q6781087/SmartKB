namespace SmartKB.AI.Ingestion;

/// <summary>
/// 本进程在数据库队列中的唯一身份。实例重启后变化，
/// 因此旧进程留下的 Parsing 租约不会被新进程误认为「自己持有」。
/// </summary>
public static class WorkerIdentity
{
    private static readonly string Raw = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    public static readonly string InstanceId = Raw.Length <= 64 ? Raw : Raw[..64];
}
