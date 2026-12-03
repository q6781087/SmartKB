using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace SmartKB.Api.Health;

/// <summary>Reuse diagnostic checks while preserving LLM degradation as a ready (HTTP 200) state.</summary>
public sealed class ApiReadinessCheck(IHealthProbe probe) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var report = await probe.CheckAsync(cancellationToken);
        return report.Status switch
        {
            "unhealthy" => HealthCheckResult.Unhealthy("Database or file storage is unavailable."),
            "degraded" => HealthCheckResult.Degraded("Optional dependencies are degraded."),
            _ => HealthCheckResult.Healthy()
        };
    }
}
