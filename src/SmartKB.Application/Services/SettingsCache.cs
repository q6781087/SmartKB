using SmartKB.Abstractions.Configuration;

namespace SmartKB.Application.Services;

/// <summary>
/// 运行时配置缓存（Singleton）。
/// SettingsService 依赖 Scoped 的 DbContext，不能自己做成单例，
/// 因此把"10 秒 TTL 缓存 + 版本号"独立出来，两者生命周期解耦。
/// 多实例部署下各实例最多有 10 秒配置延迟，后台保存后本实例立即失效。
/// </summary>
public class SettingsCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(10);
    private readonly object _sync = new();
    private RagSettings? _value;
    private LlmRuntimeSettings? _llm;
    private DateTime _ragCachedAt;
    private DateTime _llmCachedAt;
    private int _version;

    public int Version { get { lock (_sync) return _version; } }

    public RagSettings? Get()
    {
        lock (_sync)
            return _value is not null && DateTime.UtcNow - _ragCachedAt < Ttl ? _value : null;
    }

    public RagSettings Set(RagSettings settings, int? readVersion = null)
    {
        lock (_sync)
        {
            // 若查询期间有配置提交，旧请求可以使用自己的快照，但不能把它写回新版本缓存。
            if (readVersion is int version && version != _version)
                return settings with { Version = version };
            _value = settings with { Version = _version };
            _ragCachedAt = DateTime.UtcNow;
            return _value;
        }
    }

    public LlmRuntimeSettings? GetLlm()
    {
        lock (_sync)
            return _llm is not null && DateTime.UtcNow - _llmCachedAt < Ttl ? _llm : null;
    }

    public LlmRuntimeSettings SetLlm(LlmRuntimeSettings settings)
    {
        lock (_sync)
        {
            _llm = settings with { Version = _version };
            _llmCachedAt = DateTime.UtcNow;
            return _llm;
        }
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _value = null;
            _llm = null;
            _version++;
        }
    }
}
