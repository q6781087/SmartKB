using System.Diagnostics;
using FluentValidation;
using HandlerR.Abstractions;
using HandlerR.Contracts;
using Microsoft.Extensions.Configuration;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Persistence;
using SmartKB.Abstractions.Tools;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Features.AgentTools;

// 即使是试运行也会发出真实 HTTP 请求。
public sealed record TestAgentToolCommand(AgentToolTestDto Input) : IRequest<AgentToolTestResultDto>;

public sealed class TestAgentToolValidator : AbstractValidator<TestAgentToolCommand>
{
    public TestAgentToolValidator() =>
        RuleFor(x => x.Input.Arguments).NotNull().WithMessage("试运行参数不能为空")
            .OverridePropertyName(nameof(AgentToolTestDto.Arguments));
}

public sealed class TestAgentToolHandler(IAgentToolStore tools, IConfiguration configuration,
    IValidator<AgentToolUpsertDto> validator, IHttpToolExecutor executor)
    : IRequestHandler<TestAgentToolCommand, AgentToolTestResultDto>
{
    public async ValueTask<AgentToolTestResultDto> HandleAsync(TestAgentToolCommand request, CancellationToken ct)
    {
        var entity = await tools.RequireAsync(request.Input.Id, ct);
        // 此处使用库中配置，不能假设它经过了创建或更新命令。
        var dto = AgentToolMapping.ToUpsert(entity);
        var validation = await validator.ValidateAsync(dto, ct);
        if (!validation.IsValid) throw new BusinessRuleException(validation.Errors[0].ErrorMessage);
        var def = AgentToolMapping.BuildDefinition(entity.Id, dto, configuration["Tools:AllowedHosts"]);
        var args = request.Input.Arguments.ToDictionary(
            kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal);

        var sw = Stopwatch.StartNew();
        var result = await executor.InvokeDetailedAsync(def, args, ct);
        sw.Stop();
        return new AgentToolTestResultDto(result.Success, (int)sw.ElapsedMilliseconds, result.Output);
    }
}
