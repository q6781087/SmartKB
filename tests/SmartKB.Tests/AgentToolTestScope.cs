using HandlerR.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartKB.AI.Tools;
using SmartKB.Api;
using SmartKB.Infrastructure;

namespace SmartKB.Tests;

/// <summary>与 API 共用调度和校验注册，每个测试拥有独立数据库与请求作用域。</summary>
internal sealed class AgentToolTestScope : IDisposable
{
    private readonly ServiceProvider provider;
    private readonly IServiceScope scope;

    public SmartKbDbContext Db => scope.ServiceProvider.GetRequiredService<SmartKbDbContext>();
    public ISender Sender => scope.ServiceProvider.GetRequiredService<ISender>();
    public IAgentToolRegistry Registry => scope.ServiceProvider.GetRequiredService<AgentToolRegistry>();

    public AgentToolTestScope(string? allowedHosts = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tools:AllowedHosts"] = allowedHosts })
            .Build());
        services.AddScoped(_ => TestDb.Create());
        services.AddScoped<IAgentToolStore, AgentToolStore>();
        services.AddScoped<IUserStore, UserStore>();
        services.AddScoped<IRoleStore, RoleStore>();
        services.AddSingleton<AgentToolCache>();
        services.AddScoped<AgentToolRegistry>();
        services.AddScoped<IAgentToolCacheInvalidator>(sp => sp.GetRequiredService<AgentToolRegistry>());
        services.AddSingleton<IHttpToolExecutor, FakeExecutor>();
        services.AddAgentToolCqrs();
        provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        scope = provider.CreateScope();
    }

    public void Dispose()
    {
        scope.Dispose();
        provider.Dispose();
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
