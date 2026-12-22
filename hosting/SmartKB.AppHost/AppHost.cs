using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using System.Text.Json;

var builder = DistributedApplication.CreateBuilder(args);
var repositoryRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../.."));
var ephemeral = builder.Configuration.GetValue<bool>("Hosting:Ephemeral");

builder.AddDockerComposeEnvironment("compose");

var jwtSecret = builder.AddParameter("jwt-secret",
    new GenerateParameterDefault { MinLength = 64, Special = false }, secret: true, persist: true);
var adminPassword = builder.AddParameter("admin-password",
    new GenerateParameterDefault { MinLength = 24 }, secret: true, persist: true);
// 非密钥模型参数统一由 RAG 配置页面管理，Aspire 只提供密钥。
var chatKey = builder.AddParameter("chat-api-key", secret: true).AsOptional();
var embeddingKey = builder.AddParameter("embedding-api-key", secret: true).AsOptional();

// 兼容一次性升级：读取旧持久参数，但不再创建这些 Aspire 参数资源。
var legacyModel = new Dictionary<string, object>();
foreach (var (parameter, key) in new[]
{
    ("chat-mode", "llm.chat.mode"), ("chat-base-url", "llm.chat.base_url"), ("chat-model", "llm.chat.model"),
    ("embedding-mode", "llm.embedding.mode"), ("embedding-base-url", "llm.embedding.base_url"),
    ("embedding-model", "llm.embedding.model"), ("embedding-dims", "llm.embedding.dims")
})
{
    if (builder.Configuration[$"Parameters:{parameter}"] is not { Length: > 0 } value) continue;
    legacyModel[key] = key.EndsWith(".dims") ? int.Parse(value) : value;
}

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

var migrations = builder.AddDotnetProject("migrations",
        Path.Combine(repositoryRoot, "src/SmartKB.DbMigrator/SmartKB.DbMigrator.csproj"))
    .WithReference(database, connectionName: "Default")
    .WithEnvironment("SmartKB__AdminInitialPassword", adminPassword)
    .WaitFor(database)
    .PublishAsDockerFile(container => container.WithDockerfile(repositoryRoot, "src/SmartKB.DbMigrator/Dockerfile"));

var api = builder.AddDotnetProject("api", Path.Combine(repositoryRoot, "src/SmartKB.Api/SmartKB.Api.csproj"),
        options => options.LaunchProfileName = "http")
    .WithReference(database, connectionName: "Default")
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", builder.ExecutionContext.IsRunMode ? "Development" : "Production")
    .WithEnvironment("Jwt__SecretKey", jwtSecret)
    .WithEnvironment("Llm__Chat__ApiKey", chatKey)
    .WithEnvironment("Llm__Embedding__ApiKey", embeddingKey)
    .WithEnvironment("ServiceDefaults__ExposeHealthEndpoints", "true")
    .WithHttpHealthCheck("/health/ready")
    .WaitForCompletion(migrations)
    .WaitFor(database)
    .PublishAsDockerFile(container => container.WithDockerfile(repositoryRoot, "src/SmartKB.Api/Dockerfile"));

if (legacyModel.Count > 0)
    migrations.WithEnvironment("SmartKB__LegacyModelConfig", JsonSerializer.Serialize(legacyModel));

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
    migrations.PublishAsDockerComposeService((_, service) =>
    {
        service.Restart = "no";
        service.DependsOn["postgres"].Condition = "service_healthy";
    });
    // The existing Nginx configuration proxies to api:8080 and listens on port 80.
    api.WithEndpoint("http", endpoint => endpoint.TargetPort = 8080)
        .PublishAsDockerComposeService((_, service) =>
        {
            service.Name = "api";
            service.DependsOn["migrations"].Condition = "service_completed_successfully";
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

namespace SmartKB.AppHost
{
    // Public entry point marker used by Aspire.Hosting.Testing.
    public sealed class AppHostMarker;
}
