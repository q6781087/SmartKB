namespace SmartKB.AI.Parsing;

/// <summary>
/// OCR sidecar 熔断配置。识别不出内容（空文本）是 OCR 的业务结果，不计入故障；
/// 只有服务层故障（HTTP 非 2xx、调用异常、请求超时）才累计。
/// </summary>
public sealed class OcrBreakerOptions
{
    /// <summary>连续故障达到该值后开启冷却窗口；0 = 禁用熔断（行为与旧版一致）</summary>
    public int FailureThreshold { get; set; } = 3;

    /// <summary>冷却窗口（秒）；窗口结束后放行一次探测请求，成功恢复、失败重新计时</summary>
    public int CooldownSeconds { get; set; } = 60;

    public static OcrBreakerOptions FromOptions(OcrOptions options) => options.Breaker;
}

/// <summary>
/// OCR sidecar 熔断器（纯内存状态机，时间由调用方注入便于测试）。
/// 解决的问题：OCR 服务不可用时，每个疑似扫描件仍要各等一次完整超时（最长 300 秒），
/// 而入库队列是严格串行消费的——N 个扫描件 × N 次超时全部白等，期间后续文档排队。
/// 冷却窗口内直接跳过 OCR 调用（快速失败），窗口结束放行一次探测请求验证服务是否恢复。
/// </summary>
public sealed class OcrBreaker(OcrBreakerOptions options)
{
    private readonly object _gate = new();
    private int _consecutiveFailures;
    private DateTimeOffset _openedAt;
    private bool _probeInFlight;

    /// <summary>是否放行一次 OCR 调用；冷却窗口内返回 false（调用方跳过 OCR，快速失败）</summary>
    public bool TryAcquire(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (options.FailureThreshold <= 0) return true; // 禁用熔断
            if (_consecutiveFailures < options.FailureThreshold) return true;

            var cooldown = TimeSpan.FromSeconds(Math.Max(1, options.CooldownSeconds));
            if (now < _openedAt + cooldown) return false;
            if (_probeInFlight) return false; // 探测请求已在路上，其余调用继续跳过

            _probeInFlight = true; // 窗口结束：放行这一次探测，成败由 OnSuccess / OnFailure 收口
            return true;
        }
    }

    /// <summary>OCR 调用成功（HTTP 2xx 且输出可解析）：重置计数，恢复正常放行</summary>
    public void OnSuccess()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _probeInFlight = false;
        }
    }

    /// <summary>OCR 服务层故障：累计计数；达到阈值后开启（或重新开启）冷却窗口</summary>
    public void OnFailure(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (options.FailureThreshold <= 0) return;
            _probeInFlight = false;
            _consecutiveFailures++;
            if (_consecutiveFailures >= options.FailureThreshold)
                _openedAt = now;
        }
    }
}
