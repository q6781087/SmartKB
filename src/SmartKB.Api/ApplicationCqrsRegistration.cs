using FluentValidation;
using HandlerR.DependencyInjection;
using HandlerR.FluentValidation;
using SmartKB.Application.Features.AgentTools;
using SmartKB.Application.Features.Settings;

namespace SmartKB.Api;

public static class ApplicationCqrsRegistration
{
    /// <summary>所有业务模块共享同一条请求管线，Application 程序集只扫描一次。</summary>
    public static IServiceCollection AddApplicationCqrs(this IServiceCollection services)
    {
        services.AddAgentToolValidators();
        services.AddScoped<IValidator<UpdateSettingsCommand>, UpdateSettingsValidator>();
        services.AddHandlerR(config =>
        {
            config.RegisterFrom(typeof(SmartKB.Application.DependencyInjection).Assembly);
            config.AddFluentValidation();
        });
        return services;
    }
}
