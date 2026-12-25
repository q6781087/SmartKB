using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using SmartKB.Abstractions.Tools;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Features.AgentTools;

public static class AgentToolValidators
{
    public static IServiceCollection AddAgentToolValidators(this IServiceCollection services)
    {
        services.AddScoped<IValidator<AgentToolUpsertDto>, AgentToolUpsertValidator>();
        services.AddScoped<IValidator<CreateAgentToolCommand>, CreateAgentToolValidator>();
        services.AddScoped<IValidator<UpdateAgentToolCommand>, UpdateAgentToolValidator>();
        services.AddScoped<IValidator<TestAgentToolCommand>, TestAgentToolValidator>();
        return services;
    }
}

public sealed class AgentToolUpsertValidator : AbstractValidator<AgentToolUpsertDto>
{
    public AgentToolUpsertValidator()
    {
        RuleFor(x => x.DisplayName).Must(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 128)
            .WithMessage("显示名称须在 1–128 字之间");
        RuleFor(x => x.Name).NotEmpty().WithMessage("工具名不能为空")
            .Must(name => !ToolPolicy.ConflictsWithBuiltIn(name))
            .WithMessage("工具名与内置工具冲突（search_knowledge / query_ledger）：问答时内置实现优先生效，同名配置化工具不会被调用。请换一个名字");
        RuleFor(x => x.HttpMethod).NotEmpty().WithMessage("HTTP 方法不能为空");
        RuleFor(x => x.UrlTemplate).NotEmpty().WithMessage("URL 模板不能为空")
            .MaximumLength(1000).WithMessage("URL 模板过长（上限 1000 字符）");
        RuleFor(x => x.ParametersJson).NotEmpty().WithMessage("参数定义不能为空")
            .MaximumLength(8000).WithMessage("参数定义过长");
        RuleFor(x => x.AllowedKbIds).Cascade(CascadeMode.Stop)
            .Must(ids => ids is null || ids.Count <= AgentToolValidator.MaxAllowedKbIds)
            .WithMessage($"知识库范围最多 {AgentToolValidator.MaxAllowedKbIds} 个")
            .Must(ids => ids is null || ids.All(id => id > 0))
            .WithMessage("知识库 ID 必须为正整数");
    }
}

public sealed class CreateAgentToolValidator : AbstractValidator<CreateAgentToolCommand>
{
    public CreateAgentToolValidator(IValidator<AgentToolUpsertDto> validator) =>
        RuleFor(x => x.Tool).SetValidator(validator).OverridePropertyName(string.Empty);
}

public sealed class UpdateAgentToolValidator : AbstractValidator<UpdateAgentToolCommand>
{
    public UpdateAgentToolValidator(IValidator<AgentToolUpsertDto> validator) =>
        RuleFor(x => x.Tool).SetValidator(validator).OverridePropertyName(string.Empty);
}
