using HandlerR.Abstractions;
using HandlerR.Contracts;
using Microsoft.Extensions.Configuration;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Persistence;
using SmartKB.Abstractions.Tools;
using SmartKB.Application.Dtos;
using SmartKB.Abstractions.Domain.Entities;
using ITransactionScope = SmartKB.Abstractions.Persistence.ITransactionScope;

namespace SmartKB.Application.Features.AgentTools;

public sealed record CreateAgentToolCommand(AgentToolUpsertDto Tool) : IRequest<AgentToolDto>;
public sealed record UpdateAgentToolCommand(long Id, AgentToolUpsertDto Tool) : IRequest<AgentToolDto>;
public sealed record SetAgentToolEnabledCommand(long Id, bool Enabled) : IRequest<AgentToolDto>;
public sealed record DeleteAgentToolCommand(long Id) : ICommand;

public sealed class CreateAgentToolHandler(
    IAgentToolStore tools, IAgentToolCacheInvalidator registry, IConfiguration configuration)
    : IRequestHandler<CreateAgentToolCommand, AgentToolDto>
{
    public async ValueTask<AgentToolDto> HandleAsync(CreateAgentToolCommand request, CancellationToken ct)
    {
        await using var tx = request.Tool.Enabled ? await tools.BeginQuotaWriteAsync(ct) : null;
        await tools.CheckUpsertAsync(null, request.Tool, configuration, ct);
        var entity = new AgentTool { CreatedAt = DateTime.UtcNow };
        AgentToolMapping.Apply(request.Tool, entity);
        tools.Add(entity);
        await tools.SaveAndInvalidateAsync(registry, ct, tx);
        return await tools.ReadDtoAsync(entity, ct);
    }
}

public sealed class UpdateAgentToolHandler(
    IAgentToolStore tools, IAgentToolCacheInvalidator registry, IConfiguration configuration)
    : IRequestHandler<UpdateAgentToolCommand, AgentToolDto>
{
    public async ValueTask<AgentToolDto> HandleAsync(UpdateAgentToolCommand request, CancellationToken ct)
    {
        await using var tx = request.Tool.Enabled ? await tools.BeginQuotaWriteAsync(ct) : null;
        var entity = await tools.RequireAsync(request.Id, ct);
        await tools.CheckUpsertAsync(request.Id, request.Tool, configuration, ct);
        AgentToolMapping.Apply(request.Tool, entity);
        await tools.SaveAndInvalidateAsync(registry, ct, tx);
        return await tools.ReadDtoAsync(entity, ct);
    }
}

public sealed class SetAgentToolEnabledHandler(IAgentToolStore tools, IAgentToolCacheInvalidator registry)
    : IRequestHandler<SetAgentToolEnabledCommand, AgentToolDto>
{
    public async ValueTask<AgentToolDto> HandleAsync(SetAgentToolEnabledCommand request, CancellationToken ct)
    {
        await using var tx = request.Enabled ? await tools.BeginQuotaWriteAsync(ct) : null;
        var entity = await tools.RequireAsync(request.Id, ct);
        if (request.Enabled) await tools.CheckQuotaAsync(request.Id, ct);
        entity.Enabled = request.Enabled;
        entity.UpdatedAt = DateTime.UtcNow;
        await tools.SaveAndInvalidateAsync(registry, ct, tx);
        return await tools.ReadDtoAsync(entity, ct);
    }
}

public sealed class DeleteAgentToolHandler(IAgentToolStore tools, IAgentToolCacheInvalidator registry)
    : IRequestHandler<DeleteAgentToolCommand, Unit>
{
    public async ValueTask<Unit> HandleAsync(DeleteAgentToolCommand request, CancellationToken ct)
    {
        tools.Remove(await tools.RequireAsync(request.Id, ct));
        await tools.SaveAndInvalidateAsync(registry, ct);
        return Unit.Value;
    }
}

internal static class AgentToolWrites
{
    internal static async Task CheckUpsertAsync(this IAgentToolStore tools, long? id,
        AgentToolUpsertDto dto, IConfiguration configuration, CancellationToken ct)
    {
        var definition = AgentToolMapping.BuildDefinition(id ?? 0, dto, configuration["Tools:AllowedHosts"]);
        if (await tools.AnyByNameAsync(definition.Name, id, ct))
            throw new BusinessRuleException($"工具名 {definition.Name} 已存在");
        if (dto.Enabled) await tools.CheckQuotaAsync(id, ct);
    }

    internal static async Task CheckQuotaAsync(this IAgentToolStore tools, long? excludeId, CancellationToken ct)
    {
        if (await tools.CountEnabledAsync(excludeId, ct) >= ToolPolicy.MaxEnabledTools)
            throw new BusinessRuleException(
                $"同时启用的工具最多 {ToolPolicy.MaxEnabledTools} 个，请先停用其他工具");
    }

    internal static async Task SaveAndInvalidateAsync(this IAgentToolStore tools,
        IAgentToolCacheInvalidator registry, CancellationToken ct, ITransactionScope? tx = null)
    {
        await tools.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        registry.Invalidate();
    }
}
