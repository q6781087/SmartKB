using HandlerR.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Tools;
using SmartKB.Api;
using SmartKB.Application.Common;
using SmartKB.Application.Services;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.Support;

/// <summary>与 API 共用调度和校验注册，每个测试请求独立作用域，可共享同一测试数据库。</summary>
internal sealed class CqrsTestScope : IDisposable
{
    private readonly ServiceProvider provider;
    private readonly IServiceScope scope;

    public SmartKbDbContext Db => scope.ServiceProvider.GetRequiredService<SmartKbDbContext>();
    public ISender Sender => scope.ServiceProvider.GetRequiredService<ISender>();
    public IAgentToolRegistry Registry => scope.ServiceProvider.GetRequiredService<AgentToolRegistry>();

    public SettingsService Runtime => scope.ServiceProvider.GetRequiredService<SettingsService>();
    public SettingsCache Cache => scope.ServiceProvider.GetRequiredService<SettingsCache>();

    public List<long> Enqueued { get; } = [];

    public CqrsTestScope(string? allowedHosts = null, SmartKbDbContext? db = null,
        long userId = 1, bool isAdmin = false, string? storagePath = null, LlmOptions? baseline = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tools:AllowedHosts"] = allowedHosts,
                ["SmartKB:FileStoragePath"] = storagePath
            })
            .Build());
        if (db is null) services.AddScoped(_ => TestDb.Create());
        else services.AddSingleton(db); // 由调用方持有并释放
        services.AddScoped<ICurrentUser>(_ => new FakeCurrentUser(userId, isAdmin));
        services.AddScoped<IKbAccessGuard, KbAccessGuard>();
        services.AddScoped<IPermissionStore, PermissionStore>();
        services.AddScoped<IKnowledgeBaseStore, KnowledgeBaseStore>();
        services.AddScoped<IDocumentStore, DocumentStore>();
        services.AddSingleton<IDocumentQueue>(new RecordingQueue(Enqueued));
        services.AddScoped<IAgentToolStore, AgentToolStore>();
        services.AddScoped<IUserStore, UserStore>();
        services.AddScoped<IRoleStore, RoleStore>();
        services.AddSingleton<AgentToolCache>();
        services.AddScoped<AgentToolRegistry>();
        services.AddScoped<IAgentToolCacheInvalidator>(sp => sp.GetRequiredService<AgentToolRegistry>());
        services.AddSingleton<IHttpToolExecutor, FakeExecutor>();
        services.AddSingleton(baseline ?? new LlmOptions());
        services.AddSingleton<SettingsCache>();
        services.AddScoped<SettingsService>();
        services.AddScoped<ISettingsStore, SettingsStore>();
        services.AddScoped<IEmbeddingRebuildStore, EmbeddingRebuildStore>();
        services.AddSingleton<IModelConnectionTester, NoModelCalls>();
        services.AddApplicationCqrs();
        provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        scope = provider.CreateScope();
    }

    public void Dispose()
    {
        scope.Dispose();
        provider.Dispose();
    }

    private sealed class NoModelCalls : IModelConnectionTester
    {
        public Task<ModelProbeOutcome> TestAsync(string kind, LlmOptions options, CancellationToken ct) =>
            throw new InvalidOperationException("禁止真实模型调用");
    }

    private sealed class RecordingQueue(List<long> ids) : IDocumentQueue
    {
        public ValueTask EnqueueAsync(long documentId)
        {
            ids.Add(documentId);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeExecutor : IHttpToolExecutor
    {
        public Task<string> InvokeAsync(AgentToolDefinition d,
            IReadOnlyDictionary<string, object?> a, CancellationToken ct = default) =>
            Task.FromResult("模拟上游返回");

        public Task<HttpToolResult> InvokeDetailedAsync(AgentToolDefinition d,
            IReadOnlyDictionary<string, object?> a, CancellationToken ct = default) =>
            Task.FromResult(new HttpToolResult(true, "模拟上游返回"));
    }
}
