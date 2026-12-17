using HandlerR.Abstractions;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Features.AgentTools;

public sealed record ListAgentToolsQuery : IQuery<List<AgentToolDto>>;
public sealed record GetAgentToolQuery(long Id) : IQuery<AgentToolDto>;

public sealed class ListAgentToolsHandler(IAgentToolStore tools)
    : IRequestHandler<ListAgentToolsQuery, List<AgentToolDto>>
{
    public async ValueTask<List<AgentToolDto>> HandleAsync(ListAgentToolsQuery request, CancellationToken ct)
    {
        var rows = await tools.ListAsync(ct);
        var restricted = (await tools.ListRestrictedToolIdsAsync(ct)).ToHashSet();
        return rows.Select(t => t.ToDto(restricted.Contains(t.Id))).ToList();
    }
}

public sealed class GetAgentToolHandler(IAgentToolStore tools)
    : IRequestHandler<GetAgentToolQuery, AgentToolDto>
{
    public async ValueTask<AgentToolDto> HandleAsync(GetAgentToolQuery request, CancellationToken ct)
        => await tools.ReadDtoAsync(await tools.RequireAsync(request.Id, ct), ct);
}

internal static class AgentToolReads
{
    internal static async Task<AgentTool> RequireAsync(this IAgentToolStore tools, long id, CancellationToken ct)
        => await tools.FindAsync(id, ct) ?? throw new BusinessRuleException($"工具 {id} 不存在");

    internal static async Task<AgentToolDto> ReadDtoAsync(this IAgentToolStore tools, AgentTool tool, CancellationToken ct)
        => tool.ToDto(await tools.AnyGrantAsync(tool.Id, ct));
}
