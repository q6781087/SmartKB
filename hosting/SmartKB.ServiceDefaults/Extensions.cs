using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace SmartKB.ServiceDefaults;

public static class ServiceDefaultsExtensions
{
    public const string ReadinessPath = "/health/ready";
    public const string LivenessPath = "/alive";

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var standardEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        var legacyEndpoint = builder.Configuration["OpenTelemetry:OtlpEndpoint"];
        var useLegacyEndpoint = string.IsNullOrWhiteSpace(standardEndpoint)
            && !string.IsNullOrWhiteSpace(legacyEndpoint);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            if (useLegacyEndpoint)
                logging.AddOtlpExporter(options => options.Endpoint = new Uri(legacyEndpoint!));
        });

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                builder.Configuration["OTEL_SERVICE_NAME"] ?? builder.Environment.ApplicationName))
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();
                if (useLegacyEndpoint)
                    metrics.AddOtlpExporter(options => options.Endpoint = new Uri(legacyEndpoint!));
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(builder.Environment.ApplicationName)
                    .AddAspNetCoreInstrumentation(options => options.Filter = context =>
                        !context.Request.Path.StartsWithSegments("/health")
                        && !context.Request.Path.StartsWithSegments(LivenessPath))
                    .AddHttpClientInstrumentation();
                if (builder.Environment.IsDevelopment())
                    tracing.SetSampler(new AlwaysOnSampler());
                if (useLegacyEndpoint)
                    tracing.AddOtlpExporter(options => options.Endpoint = new Uri(legacyEndpoint!));
            });

        if (!string.IsNullOrWhiteSpace(standardEndpoint))
            telemetry.UseOtlpExporter();

        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);
        builder.Services.AddServiceDiscovery();
        // Retries/timeouts are opt-in per named client: LLM streams, OCR and HTTP tools have distinct semantics.
        builder.Services.ConfigureHttpClientDefaults(http => http.AddServiceDiscovery());
        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        if (app.Environment.IsDevelopment()
            || app.Configuration.GetValue<bool>("ServiceDefaults:ExposeHealthEndpoints"))
        {
            app.MapHealthChecks(ReadinessPath, new HealthCheckOptions
            {
                Predicate = registration => registration.Tags.Contains("ready")
            }).AllowAnonymous();
            app.MapHealthChecks(LivenessPath, new HealthCheckOptions
            {
                Predicate = registration => registration.Tags.Contains("live")
            }).AllowAnonymous();
        }
        return app;
    }
}
