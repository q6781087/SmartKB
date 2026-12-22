using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SmartKB.Api.Health;
using SmartKB.ServiceDefaults;

namespace SmartKB.Hosting.Tests;

public sealed class HealthEndpointTests
{
    // 就绪接口按依赖状态返回 HTTP 状态且保留原诊断路由。
    [Theory]
    [InlineData("healthy", HttpStatusCode.OK)]
    [InlineData("degraded", HttpStatusCode.OK)]
    [InlineData("unhealthy", HttpStatusCode.ServiceUnavailable)]
    public async Task Readiness_ReflectsDependenciesAndPreservesDiagnosticsRoute(string status, HttpStatusCode expected)
    {
        await using var app = CreateApp("Development", status, expose: false);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("existing-diagnostics", await client.GetStringAsync("/health", ct));
        using var ready = await client.GetAsync("/health/ready", ct);
        Assert.Equal(expected, ready.StatusCode);
        Assert.Equal("Healthy", await client.GetStringAsync("/alive", ct));
    }

    // 生产环境必须显式启用新增探活端点。
    [Theory]
    [InlineData(false, HttpStatusCode.NotFound)]
    [InlineData(true, HttpStatusCode.OK)]
    public async Task Production_RequiresExplicitProbeActivation(bool expose, HttpStatusCode expected)
    {
        await using var app = CreateApp("Production", "healthy", expose);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;
        foreach (var path in new[] { "/health/ready", "/alive" })
        {
            using var response = await client.GetAsync(path, ct);
            Assert.Equal(expected, response.StatusCode);
        }
        Assert.Equal("existing-diagnostics", await client.GetStringAsync("/health", ct));
    }

    private static WebApplication CreateApp(string environment, string status, bool expose)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["ServiceDefaults:ExposeHealthEndpoints"] = expose.ToString();
        builder.AddServiceDefaults();
        builder.Services.AddScoped<IHealthProbe>(_ => new StubProbe(status));
        builder.Services.AddHealthChecks().AddCheck<ApiReadinessCheck>("dependencies", tags: ["ready"]);
        var app = builder.Build();
        app.MapGet("/health", () => Results.Text("existing-diagnostics"));
        app.MapDefaultEndpoints();
        return app;
    }

    private sealed class StubProbe(string status) : IHealthProbe
    {
        public Task<HealthReport> CheckAsync(CancellationToken ct = default) =>
            Task.FromResult(new HealthReport(status, "ok", DateTime.UtcNow, []));
    }
}
