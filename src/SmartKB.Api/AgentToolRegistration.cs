using FluentValidation;
using HandlerR.DependencyInjection;
using HandlerR.FluentValidation;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.AgentTools;

namespace SmartKB.Api;

public static class AgentToolRegistration
{
    public static IServiceCollection AddAgentToolCqrs(this IServiceCollection services)
    {
        services.AddScoped<IValidator<AgentToolUpsertDto>, AgentToolUpsertValidator>();
        services.AddScoped<IValidator<CreateAgentToolCommand>, CreateAgentToolValidator>();
        services.AddScoped<IValidator<UpdateAgentToolCommand>, UpdateAgentToolValidator>();
        services.AddScoped<IValidator<TestAgentToolCommand>, TestAgentToolValidator>();
        services.AddHandlerR(config =>
        {
            config.RegisterFromAssemblyContaining<CreateAgentToolHandler>();
            config.AddFluentValidation();
        });
        return services;
    }
}
