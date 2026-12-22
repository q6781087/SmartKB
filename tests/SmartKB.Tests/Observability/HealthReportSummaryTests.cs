using SmartKB.Api.Health;
using Xunit;

namespace SmartKB.Tests.Observability;

/// <summary>
/// 匿名 /health 的响应裁剪是纯函数（HealthReport.ToSummary），
/// 边界只有一条：对外绝不带 Detail——存储路径、LLM 端点、数据库错误消息。
/// </summary>
public class HealthReportSummaryTests
{
    private static readonly HealthReport Full = new(
        "degraded", "ok", new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc),
        [
            new("database", "healthy", 12, null),
            new("pgvector", "healthy", 8, "vector扩展=有、HNSW=有、全文GIN索引=有"),
            new("storage", "healthy", 3, "/app/storage"),
            new("llm", "degraded", 180, "对话: 可达（HTTP 200，Online）；向量: 探活失败（Local）: connection refused")
        ]);

    // 精简版保留分项名，状态，耗时与顺序。
    [Fact]
    public void Summary_PreservesCheckNamesStatusesDurationsAndOrder()
    {
        var summary = Full.ToSummary();

        Assert.Equal(Full.Status, summary.Status);
        Assert.Equal(Full.Db, summary.Db);
        Assert.Equal(Full.CheckedAt, summary.CheckedAt);
        Assert.Equal(4, summary.Checks.Count);
        for (var i = 0; i < Full.Checks.Count; i++)
        {
            Assert.Equal(Full.Checks[i].Name, summary.Checks[i].Name);
            Assert.Equal(Full.Checks[i].Status, summary.Checks[i].Status);
            Assert.Equal(Full.Checks[i].LatencyMs, summary.Checks[i].LatencyMs);
        }
    }

    // 精简版类型本身没有 Detail 字段。
    [Fact]
    public void SummaryType_ExcludesDetailProperty()
    {
        // HealthComponentSummary 是 record，编译期就没有 Detail；
        // 序列化输出只可能有 name/status/latencyMs 三个属性。
        var summary = Full.ToSummary();
        var element = Assert.Single(summary.Checks, c => c.Name == "llm");

        var json = System.Text.Json.JsonSerializer.Serialize(element);
        Assert.DoesNotContain("detail", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refused", json);
        Assert.DoesNotContain("/app/storage", json);
    }

    // 没有分项时，摘要仍保留完整结构。
    [Fact]
    public void Summary_PreservesStructureForEmptyChecks()
    {
        var empty = new HealthReport("healthy", "ok", DateTime.UtcNow, []);
        var summary = empty.ToSummary();

        Assert.Equal("healthy", summary.Status);
        Assert.Empty(summary.Checks);
    }
}
