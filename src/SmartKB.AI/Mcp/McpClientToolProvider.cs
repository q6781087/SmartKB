using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Tools;

namespace SmartKB.AI.Mcp;

/// <summary>
/// 从配置声明的外部 MCP Server 拉取工具，供问答编排器注入模型。
///
/// 三条边界（都是踩过坑之后定下的）：
/// 1. 工具调用依赖 McpClient 存活，所以 client 与工具列表必须一起缓存，不能拉完就释放；
/// 2. 单个 Server 超时/宕机只跳过它自己，失败时保留上一轮缓存，不让外部依赖拖垮问答；
/// 3. 外部工具名撞内置保留名（search_knowledge / query_ledger）一律丢弃并告警，
///    否则外部 Server 能借同名工具覆盖内置检索的权限口径。
/// </summary>
public sealed class McpClientToolProvider(
    IOptions<McpOptions> options,
    ILogger<McpClientToolProvider> logger) : IMcpClientToolProvider, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CacheEntry? _cache;
    private bool _disposed;

    public async Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken ct = default)
    {
        if (_disposed) return [];
        var configs = McpClientServerConfig.ParseAll(options.Value.ClientServersJson)
            .Where(c => c.Enabled).ToList();
        if (configs.Count == 0) return [];

        var cache = _cache;
        if (cache is not null && DateTimeOffset.UtcNow < cache.ExpiresAt)
            return cache.Tools;

        await _gate.WaitAsync(ct);
        try
        {
            cache = _cache;
            if (cache is not null && DateTimeOffset.UtcNow < cache.ExpiresAt)
                return cache.Tools;

            var ttl = TimeSpan.FromSeconds(Math.Clamp(options.Value.ToolsCacheSeconds, 10, 3600));
            var timeout = TimeSpan.FromSeconds(Math.Clamp(options.Value.ListToolsTimeoutSeconds, 1, 60));
            var (tools, clients) = await LoadAsync(configs, timeout, ct);
            if (tools.Count == 0 && clients.Count == 0 && cache is not null)
            {
                // 本轮全部 Server 都失败：保留旧 client 与旧工具，短延后重试，
                // 绝不替换缓存（替换会释放旧 client，让刚返回的旧工具失效）。
                _cache = new CacheEntry(cache.Tools, cache.Clients,
                    DateTimeOffset.UtcNow.Add(TimeSpan.FromSeconds(30)));
                return cache.Tools;
            }

            var previous = _cache;
            _cache = new CacheEntry(tools, clients, DateTimeOffset.UtcNow.Add(ttl));
            previous?.Dispose();
            return tools;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(IReadOnlyList<AITool> Tools, List<McpClient> Clients)> LoadAsync(
        List<McpClientServerConfig> configs, TimeSpan timeout, CancellationToken ct)
    {
        var tools = new List<AITool>();
        var clients = new List<McpClient>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var config in configs)
        {
            try
            {
                var headers = BuildHeaders(config);
                if (headers is null) continue;

                var transport = new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(config.Url),
                    AdditionalHeaders = headers
                });

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);

                var client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
                var discovered = await client.ListToolsAsync(cancellationToken: cts.Token);
                clients.Add(client);

                foreach (var tool in discovered)
                {
                    if (ToolPolicy.ConflictsWithBuiltIn(tool.Name))
                    {
                        logger.LogWarning("外部 MCP Server {Server} 的工具 {Tool} 与内置工具重名，已忽略",
                            config.Name, tool.Name);
                        continue;
                    }
                    if (!seen.Add(tool.Name))
                    {
                        logger.LogWarning("外部 MCP 工具 {Tool} 重名（Server {Server}），已忽略后者",
                            tool.Name, config.Name);
                        continue;
                    }
                    tools.Add(tool);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // 用户断开，交给上层终止
            }
            catch (Exception ex)
            {
                // 超时/网络故障/协议错误都只影响这一个 Server
                logger.LogWarning(ex, "外部 MCP Server {Server} 工具加载失败，已跳过", config.Name);
            }
        }

        return (tools, clients);
    }

    /// <summary>鉴权头的值只从环境变量取；声明了环境变量却没有值时跳过该 Server，不裸连。</summary>
    private static Dictionary<string, string>? BuildHeaders(McpClientServerConfig config)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(config.AuthEnvVar))
        {
            var secret = Environment.GetEnvironmentVariable(config.AuthEnvVar);
            if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(config.AuthHeaderName))
                return null;
            headers[config.AuthHeaderName] = (config.AuthValuePrefix ?? string.Empty) + secret;
        }
        return headers;
    }

    private sealed class CacheEntry(
        IReadOnlyList<AITool> tools, List<McpClient> clients, DateTimeOffset expiresAt) : IDisposable
    {
        public IReadOnlyList<AITool> Tools { get; } = tools;
        public List<McpClient> Clients { get; } = clients;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public void Dispose()
        {
            foreach (var client in Clients)
                _ = client.DisposeAsync();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cache?.Dispose();
        _gate.Dispose();
    }
}
