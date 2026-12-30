using HandlerR.Abstractions;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Persistence;
using SmartKB.AI.Agent;
using SmartKB.AI.Retrieval;
using SmartKB.AI.Tools;
using SmartKB.Application.Features.Permissions;

namespace SmartKB.Api.A2a;

/// <summary>
/// A2A Agent 的运行时后端：把"身份 → 可见知识库 → 检索回答"收敛到一处，
/// 与端点JSON-RPC协议解耦，便于最小 host 测试在不连数据库的情况下锁定权限边界。
/// </summary>
public interface IA2aAgentRuntime
{
    /// <summary>按身份解析可见知识库范围；管理员 Accessible=null（全部）</summary>
    Task<(List<long>? Accessible, List<KnowledgeBaseBrief> Briefs, bool IsAdmin)> ResolveScopeAsync(
        GatewayIdentity identity, CancellationToken ct);

    /// <summary>在给定范围内检索并格式化回答文本</summary>
    Task<string> AnswerAsync(
        GatewayIdentity identity, List<long>? accessible, string question, CancellationToken ct);
}

public sealed class A2aAgentRuntime(
    ISender sender,
    IKnowledgeBaseStore kbs,
    IKnowledgeRetrievalService retrieval,
    IRagSettingsProvider settingsProvider) : IA2aAgentRuntime
{
    public async Task<(List<long>? Accessible, List<KnowledgeBaseBrief> Briefs, bool IsAdmin)> ResolveScopeAsync(
        GatewayIdentity identity, CancellationToken ct)
    {
        var accessible = await sender.SendAsync(new GetAccessibleKbIdsQuery(identity.UserId), ct);
        var briefs = await kbs.ListBriefAsync(accessible, ct);
        return (accessible, briefs, identity.IsAdmin);
    }

    public async Task<string> AnswerAsync(
        GatewayIdentity identity, List<long>? accessible, string question, CancellationToken ct)
    {
        var settings = await settingsProvider.GetAsync(ct);
        var caller = new ToolCaller(identity.UserId, identity.IsAdmin);
        var chunks = await retrieval.SearchAsync(question, accessible, settings.TopK, null, caller, ct);
        var indexes = Enumerable.Range(1, chunks.Count).ToList();
        return EvidenceFormatter.FormatResults(chunks, indexes);
    }
}
