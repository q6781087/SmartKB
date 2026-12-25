using System.ComponentModel;
using HandlerR.Abstractions;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Agent;
using SmartKB.AI.Retrieval;
using SmartKB.AI.Tools;
using SmartKB.Application.Features.Permissions;

namespace SmartKB.Api.Mcp;

/// <summary>
/// 把 SmartKB 的两项核心能力暴露成标准 MCP 工具，供外部 Agent（Claude Desktop / Cursor / 自研助手等）
/// 通过 /mcp 调用。与问答内置工具共用同一套服务与格式化口径：
///   - 知识库范围一律按鉴权身份经 GetAccessibleKbIdsQuery 计算，参数无权扩大；
///   - 文档级授权由 retrieval / ledger 的 caller 参数强制，与 SignalR、OpenAI 网关完全同构。
///
/// 每个工具方法由 SDK 从 DI 构造新实例（每次调用一个 scope），因此可以直接注入
/// IHttpContextAccessor 与 Scoped 服务；鉴权身份由 McpAuthMiddleware 在 HTTP 入口写入 Items。
/// </summary>
[McpServerToolType]
public sealed class SmartKmMcpTools(
    IHttpContextAccessor http,
    ISender sender,
    IRagSettingsProvider settingsProvider,
    IKnowledgeRetrievalService retrieval,
    ILedgerQueryService ledger,
    ILogger<SmartKmMcpTools> logger)
{
    /// <summary>鉴权中间件写入的身份键；工具本身不再解析 Authorization 头，避免两条解析口径漂移。</summary>
    internal const string IdentityItemKey = "SmartKB.McpIdentity";

    [McpServerTool(Name = "search_knowledge", Title = "检索企业知识库", ReadOnly = true)]
    [Description("在调用者有权访问的企业知识库中做语义检索，返回最相关的文档片段。" +
        "filters 为 JSON 数组字符串，按客户自定义字段筛选文档，例如 " +
        "[{\"field\":\"contract_year\",\"op\":\"gte\",\"value\":\"2025\"}]；" +
        "op 仅支持 eq/contains/gt/gte/lt/lte；不需要过滤时传空字符串 \"\"。" +
        "kb_id 可选，用于限定单个知识库；无权访问时返回错误。")]
    public async Task<string> SearchKnowledgeAsync(
        string question,
        string? filters = null,
        long? kb_id = null,
        CancellationToken ct = default)
    {
        var (identity, scope, error) = await ResolveScopeAsync(kb_id, ct);
        if (error is not null || identity is null)
            return error ?? "错误：未通过 MCP 鉴权，请检查 Authorization 头";

        var settings = await settingsProvider.GetAsync(ct);
        List<MetadataFilter> parsed;
        try
        {
            parsed = MetadataFilterEngine.ParseFilters(filters);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException)
        {
            return $"错误：filters 格式不正确（{ex.Message}），应传 JSON 数组，不需要过滤时传空字符串。";
        }

        try
        {
            var caller = new ToolCaller(identity.UserId, identity.IsAdmin);
            var chunks = await retrieval.SearchAsync(
                question, scope, settings.TopK, parsed, caller, ct);
            var indexes = Enumerable.Range(1, chunks.Count).ToList();
            return EvidenceFormatter.FormatResults(chunks, indexes);
        }
        catch (ArgumentException ex)
        {
            return $"错误：{ex.Message}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MCP 知识库检索失败 UserId={UserId}", identity.UserId);
            return "错误：知识库检索失败，请稍后重试";
        }
    }

    [McpServerTool(Name = "query_ledger", Title = "查询企业台账", ReadOnly = true)]
    [Description("按条件精确查询 Excel 台账数据。kb_id 必填；filters 为 JSON 数组字符串，" +
        "每项含 field/op/value，最多 8 个条件，field 必须是台账真实列名，" +
        "op 仅支持 eq/contains/gt/gte/lt/lte。默认最多返回 50 行明细；" +
        "需要总数、合计、平均值、最大最小值时传 aggregate（count/sum/avg/min/max），" +
        "sum/avg/min/max 需同时传 aggregate_field。适合查合同金额、设备编号、日期范围等精确数据。")]
    public async Task<string> QueryLedgerAsync(
        long kb_id,
        string? filters = null,
        string? aggregate = null,
        string? aggregate_field = null,
        CancellationToken ct = default)
    {
        var (identity, scope, error) = await ResolveScopeAsync(kb_id, ct);
        if (error is not null || identity is null)
            return error ?? "错误：未通过 MCP 鉴权，请检查 Authorization 头";

        var caller = new ToolCaller(identity.UserId, identity.IsAdmin);
        List<LedgerFilter> parsedFilters;
        try
        {
            parsedFilters = LedgerFilterParser.Parse(filters);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException)
        {
            return $"错误：filters 格式不正确（{ex.Message}），应传 JSON 数组，不需要过滤时传空字符串。";
        }

        try
        {
            var ledgerFields = await ledger.GetLedgerFieldsAsync(kb_id, ct);
            if (ledgerFields.Count == 0)
                return $"错误：知识库 {kb_id} 没有台账数据（仅启用台账双轨的 Excel 库有）";

            if (!string.IsNullOrWhiteSpace(aggregate))
            {
                var result = await ledger.AggregateAsync(
                    kb_id, parsedFilters, aggregate, aggregate_field, caller, ct);
                return ChatOrchestrator.FormatAggregate(result, aggregate.Trim(), aggregate_field);
            }

            var rows = await ledger.QueryAsync(kb_id, parsedFilters, maxRows: 50, caller, ct);
            if (rows.Count == 0) return "（台账中无匹配数据）";

            var header = string.Join(" | ", ledgerFields);
            var body = string.Join("\n", rows.Select(r =>
                string.Join(" | ", ledgerFields.Select(f => r.TryGetValue(f, out var v) ? v : ""))));
            return $"共 {rows.Count} 行（字段：{string.Join("、", ledgerFields)}）\n{header}\n{body}";
        }
        catch (ArgumentException ex)
        {
            return $"错误：{ex.Message}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MCP 台账查询失败 UserId={UserId} KbId={KbId}", identity.UserId, kb_id);
            return "错误：台账查询失败，请稍后重试";
        }
    }

    /// <summary>
    /// 统一算权限范围。返回 (身份, 范围, 错误文本)，错误文本非空时调用方应直接返回它。
    /// kb_id 若指定，先校验是否在可访问列表内，再把范围收窄到单库——绝不把限制只写进描述。
    /// </summary>
    private async Task<(GatewayIdentity? Identity, List<long>? Scope, string? Error)> ResolveScopeAsync(
        long? kbId, CancellationToken ct)
    {
        var identity = http.HttpContext?.Items[IdentityItemKey] as GatewayIdentity;
        if (identity is null)
            return (null, null, "错误：未通过 MCP 鉴权，请检查 Authorization 头");

        var accessible = await sender.SendAsync(new GetAccessibleKbIdsQuery(identity.UserId), ct);
        if (kbId is { } id)
        {
            if (accessible is not null && !accessible.Contains(id))
                return (null, null, $"错误：无权访问知识库 {id}");
            return (identity, [id], null);
        }
        return (identity, accessible, null);
    }
}
