using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Configuration;
using SmartKB.Infrastructure;

namespace SmartKB.Api.Health;

/// <summary>单分项检查结果。Status: healthy / degraded / unhealthy / skipped</summary>
public record HealthComponent(string Name, string Status, int LatencyMs, string? Detail);

/// <summary>
/// 健康检查报告。保留 Db 字段兼容旧版 { status, db } 响应；
/// 新增 Checks 分项与整体健康等级，供 Docker/网关探活与运维排障。
/// </summary>
public record HealthReport(
    string Status, string Db, DateTime CheckedAt, IReadOnlyList<HealthComponent> Checks);

public interface IHealthProbe
{
    Task<HealthReport> CheckAsync(CancellationToken ct = default);
}

/// <summary>
/// 分项探活：数据库 / pgvector 扩展与索引 / 文件存储可写 / LLM 端点连通性。
///
/// 分级原则（直接影响容器会不会被误杀）：
/// - database、storage 不可用 → unhealthy（HTTP 503），服务确实不能工作；
/// - pgvector 索引缺失、LLM 端点不可达或凭据错 → degraded（HTTP 200），
///   LLM 临时抖动不应触发编排器重启容器；
/// - 非关系型 provider（单测）→ skipped，不参与评级。
///
/// 同一个 Scoped DbContext 不能被多个并行 Task 共用（EF 非线程安全），
/// 因此 database、pgvector 与运行时 LLM 配置读取串行执行；文件存储与 LLM 探活可并行。
/// 密钥只用于发请求，绝不回显到 Detail。
/// </summary>
public class HealthProbe(
    SmartKbDbContext db,
    IConfiguration configuration,
    IHttpClientFactory httpFactory,
    HealthCheckCache cache,
    ILogger<HealthProbe> logger,
    ILlmSettingsProvider? llmSettings = null) : IHealthProbe
{
    private const string Healthy = "healthy";
    private const string Degraded = "degraded";
    private const string Unhealthy = "unhealthy";
    private const string Skipped = "skipped";

    public async Task<HealthReport> CheckAsync(CancellationToken ct = default)
    {
        // 高频探活复用 10 秒内的结果，避免每 5 秒打一次 LLM /models
        if (cache.Get() is { } cached) return cached;

        // llmSettings 的实现也会访问同一个 Scoped DbContext，必须等数据层探活完成。
        var dataChecks = await CheckDataLayerAsync(ct);
        var parts = await Task.WhenAll(CheckStorageAsync(ct), CheckLlmAsync(ct));

        var checks = dataChecks.Concat(parts.SelectMany(x => x)).ToList();
        var dbStatus = checks.First(c => c.Name == "database").Status;
        var status = checks.Any(c => c.Status == Unhealthy) ? Unhealthy
            : checks.Any(c => c.Status == Degraded) ? Degraded
            : Healthy;

        var report = new HealthReport(
            status, dbStatus == Healthy ? "ok" : "error", DateTime.UtcNow, checks);
        cache.Set(report);
        return report;
    }

    /// <summary>数据库 + 向量能力，串行共用一个 DbContext</summary>
    private async Task<List<HealthComponent>> CheckDataLayerAsync(CancellationToken ct)
    {
        var result = new List<HealthComponent>();
        var sw = Stopwatch.StartNew();

        bool connected;
        try
        {
            connected = await db.Database.CanConnectAsync(ct);
            result.Add(new HealthComponent("database", connected ? Healthy : Unhealthy,
                (int)sw.ElapsedMilliseconds, connected ? null : "无法连接数据库"));
        }
        catch (Exception ex)
        {
            result.Add(Fail("database", sw, ex));
            connected = false;
        }

        if (!connected || !db.Database.IsRelational())
        {
            result.Add(new HealthComponent("pgvector", Skipped, 0,
                connected ? "非关系型 provider（测试环境）" : "数据库不可用，跳过检查"));
            return result;
        }

        sw.Restart();
        try
        {
            var conn = db.Database.GetDbConnection();
            var closeAfter = conn.State != System.Data.ConnectionState.Open;
            if (closeAfter) await conn.OpenAsync(ct);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT
                      EXISTS(SELECT 1 FROM pg_extension WHERE extname = 'vector') AS has_ext,
                      EXISTS(SELECT 1 FROM pg_indexes WHERE tablename = 'kb_chunks'
                             AND indexdef ILIKE '%hnsw%') AS has_hnsw,
                      EXISTS(SELECT 1 FROM pg_indexes
                             WHERE indexname = 'IX_kb_chunks_Content_Fts') AS has_fts
                    """;

                bool hasExt = false, hasHnsw = false, hasFts = false;
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    if (await reader.ReadAsync(ct))
                    {
                        hasExt = reader.GetBoolean(0);
                        hasHnsw = reader.GetBoolean(1);
                        hasFts = reader.GetBoolean(2);
                    }
                }

                var missing = new List<string>();
                if (!hasExt) missing.Add("vector 扩展");
                if (!hasHnsw) missing.Add("HNSW 向量索引");
                var detail = $"vector扩展={(hasExt ? "有" : "无")}、HNSW={(hasHnsw ? "有" : "无")}、" +
                             $"全文GIN索引={(hasFts ? "有" : "无")}";
                result.Add(new HealthComponent("pgvector",
                    missing.Count > 0 ? Degraded : Healthy,
                    (int)sw.ElapsedMilliseconds,
                    missing.Count > 0 ? "缺失：" + string.Join("、", missing) : detail));
            }
            finally
            {
                if (closeAfter) await conn.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            result.Add(Fail("pgvector", sw, ex, Degraded));
        }

        return result;
    }

    private async Task<List<HealthComponent>> CheckStorageAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // 与 DocumentService 保持同一路径解析规则（相对工作目录）
            var root = configuration["SmartKB:FileStoragePath"] ?? "AppData/files";
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, $".health-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(probe, "ok", ct);
            File.Delete(probe);

            return [new HealthComponent("storage", Healthy, (int)sw.ElapsedMilliseconds,
                Path.GetFullPath(root))];
        }
        catch (Exception ex)
        {
            return [Fail("storage", sw, ex)];
        }
    }

    private async Task<List<HealthComponent>> CheckLlmAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        // 运行时模型配置（后台 llm.chat.* 覆盖）优先；无提供者（单测）回退部署配置
        LlmRuntimeSettings? runtime = null;
        if (llmSettings is not null)
        {
            try
            {
                runtime = await llmSettings.GetAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "健康检查无法读取运行时模型配置");
                return [new HealthComponent("llm", Degraded, (int)sw.ElapsedMilliseconds,
                    "无法读取运行时模型配置")];
            }
        }
        runtime ??= LlmRuntimeSettings.Empty;

        string Val(string runtimeValue, string configKey, string fallback) =>
            !string.IsNullOrWhiteSpace(runtimeValue) ? runtimeValue.Trim()
            : configuration[configKey] is { Length: > 0 } c ? c : fallback;

        var chatMode = LlmModes.Normalize(
            Val(runtime.ChatMode, "Llm:Chat:Mode", LlmModes.Online), LlmModes.Online);
        var chatBase = Val(runtime.ChatBaseUrl, "Llm:Chat:BaseUrl", "https://open.bigmodel.cn/api/paas/v4");
        var chatKey = configuration["Llm:Chat:ApiKey"] ?? "";

        var embedMode = LlmModes.Normalize(
            Val(runtime.EmbeddingMode, "Llm:Embedding:Mode", LlmModes.Local), LlmModes.Local);
        var embedBase = Val(runtime.EmbeddingBaseUrl, "Llm:Embedding:BaseUrl", "http://localhost:11434/v1");
        var embedKey = configuration["Llm:Embedding:ApiKey"] ?? "";

        // Chat 与 Embedding 各自探活，合并为一个 llm 分项（对外契约保持四项检查不变）
        var chat = await ProbeAsync("对话", chatMode, chatBase, chatKey, ct);
        var embed = await ProbeAsync("向量", embedMode, embedBase, embedKey, ct);

        var status = chat.Status == Healthy && embed.Status == Healthy ? Healthy : Degraded;
        var detail = $"对话: {chat.Detail}；向量: {embed.Detail}";
        return [new HealthComponent("llm", status, (int)sw.ElapsedMilliseconds, detail)];
    }

    /// <summary>统一探活 OpenAI 兼容 /models；密钥只用于发请求，绝不写进 Detail。</summary>
    private async Task<(string Status, string Detail)> ProbeAsync(
        string label, string mode, string baseUrl, string apiKey, CancellationToken ct)
    {
        if (!LlmModes.IsLocal(mode) && string.IsNullOrWhiteSpace(apiKey))
            return (Degraded, $"{label} 模式 {mode} 未配置 ApiKey");

        try
        {
            var client = httpFactory.CreateClient("health-llm");
            var baseUri = new Uri(OpenAiEndpoint.Normalize(baseUrl));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "models"));
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await client.SendAsync(request, timeout.Token);
            var code = (int)response.StatusCode;

            // 只要不是网络错误 / 5xx，就说明端点可达；404 多为厂商不提供 /models，不算故障
            if (code >= 500)
                return (Degraded, $"{label} 端点返回 HTTP {code}（{mode}）");
            if (code is 401 or 403)
                return (Degraded, $"{label} 凭据被拒绝（HTTP {code}，{mode}）");

            return (Healthy, $"{label} 可达（HTTP {code}，{mode}）");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Label} 端点探活失败", label);
            // 超时/网络不可达属于 degraded，不让编排器因此重启容器
            var message = ex.Message.Length > 80 ? ex.Message[..80] : ex.Message;
            return (Degraded, $"{label} 探活失败（{mode}）：{message}");
        }
    }

    private HealthComponent Fail(string name, Stopwatch sw, Exception ex, string status = Unhealthy)
    {
        logger.LogWarning(ex, "健康检查分项 {Name} 失败", name);
        var message = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
        return new HealthComponent(name, status, (int)sw.ElapsedMilliseconds, message);
    }
}
