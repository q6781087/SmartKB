using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Aspire.Hosting.Docker.Resources.ServiceNodes;

var builder = DistributedApplication.CreateBuilder(args);
var repositoryRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../.."));
var ephemeral = builder.Configuration.GetValue<bool>("Hosting:Ephemeral");

builder.AddDockerComposeEnvironment("compose");

var jwtSecret = builder.AddParameter("jwt-secret",
    new GenerateParameterDefault { MinLength = 64, Special = false }, secret: true, persist: true);
var adminPassword = builder.AddParameter("admin-password",
    new GenerateParameterDefault { MinLength = 24 }, secret: true, persist: true);
var agnesKey = builder.AddParameter("agnes-api-key", secret: true).AsOptional();
var cloudKey = builder.AddParameter("cloud-api-key", secret: true).AsOptional();
var llmMode = builder.AddParameter("llm-mode", "Agnes", publishValueAsDefault: true);
var ollamaUrl = builder.AddParameter("ollama-url", "http://localhost:11434", publishValueAsDefault: true);

var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector")
    .WithImageTag("pg17")
    .WithEnvironment("POSTGRES_DB", "smartkb")
    .PublishAsDockerComposeService((_, service) => service.Healthcheck = new Healthcheck
    {
        Test = ["CMD-SHELL", "pg_isready -U postgres -d smartkb"],
        Interval = "5s",
        Timeout = "3s",
        StartPeriod = "10s",
        Retries = 20
    });
if (!ephemeral)
{
    // pgvector's pg17 tag is not a numeric PostgreSQL tag; use the PG17 mount explicitly.
    postgres.WithVolume("smartkb-aspire-pgdata", "/var/lib/postgresql/data");
}
var database = postgres.AddDatabase("smartkb");

var api = builder.AddDotnetProject("api", Path.Combine(repositoryRoot, "src/SmartKB.Api/SmartKB.Api.csproj"),
        options => options.LaunchProfileName = "http")
    .WithReference(database, connectionName: "Default")
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", builder.ExecutionContext.IsRunMode ? "Development" : "Production")
    .WithEnvironment("Jwt__SecretKey", jwtSecret)
    .WithEnvironment("SmartKB__AdminInitialPassword", adminPassword)
    .WithEnvironment("Llm__Mode", llmMode)
    .WithEnvironment("Llm__Agnes__ApiKey", agnesKey)
    .WithEnvironment("Llm__Cloud__ApiKey", cloudKey)
    .WithEnvironment("Llm__Local__BaseUrl", ollamaUrl)
    .WithEnvironment("ServiceDefaults__ExposeHealthEndpoints", "true")
    .WithHttpHealthCheck("/health/ready")
    .WaitFor(database)
    .PublishAsDockerFile(container => container.WithDockerfile(repositoryRoot, "src/SmartKB.Api/Dockerfile"));

if (ephemeral)
{
    api.WithEnvironment("SmartKB__FileStoragePath",
        builder.Configuration["Hosting:StoragePath"]
        ?? throw new InvalidOperationException("Ephemeral hosting requires Hosting:StoragePath."));
}
else
{
    api.WithVolume("smartkb-aspire-files", "/app/storage", env: "SmartKB__FileStoragePath");
}

var web = builder.AddViteApp("web", Path.Combine(repositoryRoot, "web"))
    .WithPnpm(installArgs: ["--frozen-lockfile"])
    .WithEnvironment("API_BASE_URL", api.GetEndpoint("http"))
    .WithReference(api)
    .WithHttpHealthCheck("/")
    .WithExternalHttpEndpoints()
    .WaitFor(api);

if (builder.ExecutionContext.IsPublishMode)
{
    // The existing Nginx configuration proxies to api:8080 and listens on port 80.
    api.WithEndpoint("http", endpoint => endpoint.TargetPort = 8080)
        .PublishAsDockerComposeService((_, service) =>
        {
            service.Name = "api";
            service.Restart = "unless-stopped";
            service.DependsOn["postgres"].Condition = "service_healthy";
        });
    web.WithEndpoint("http", endpoint => endpoint.TargetPort = 80)
        .PublishAsDockerComposeService((_, service) =>
        {
            service.Name = "web";
            service.Restart = "unless-stopped";
        });
}

builder.Build().Run();

namespace SmartKB.Hosting
{
    // Public entry point marker used by Aspire.Hosting.Testing.
    public sealed class AppHostMarker;
}
