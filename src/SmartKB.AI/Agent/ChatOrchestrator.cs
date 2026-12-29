using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Chat;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;
using SmartKB.Abstractions.Tools;
using SmartKB.AI.Cost;
using SmartKB.AI.Embedding;
using SmartKB.AI.Mcp;
using SmartKB.AI.Retrieval;
using SmartKB.AI.Tools;

namespace SmartKB.AI.Agent;

/// <summary>流式增量类型</summary>
public enum DeltaKind
{
    /// <summary>生成文本增量</summary>
    Token,

    /// <summary>检索命中的引用（流式过程中累积，最终完整版随 Done 落库）</summary>
    Citations,

    /// <summary>回答结束</summary>
    Done,

    /// <summary>错误（流式流程终止）</summary>
    Error
}

/// <summary>流式增量</summary>
public record StreamDelta(
    DeltaKind Kind,
    string Text,
    IReadOnlyList<Citation>? Citations = null);

/// <summary>
/// 单次问答的可选覆盖项。SignalR 走配置中心默认值（options = null）；
/// OpenAI 兼容网关可在配置允许时携带请求里的 system / temperature / max_tokens。
/// 权限范围与工具白名单不在此处——它们由调用方以独立参数强制传入，不接受请求覆盖。
/// </summary>
public sealed record ChatRequestOptions(
    string? SystemPrompt = null,
    float? Temperature = null,
    int? MaxOutputTokens = null);

/// <summary>
/// 单次问答观测追踪器：编排过程中实时写入，无论成功/失败/断连，
/// 调用方（Hub）最终从 Snapshot() 取数落库 ai_invocation_logs。
/// </summary>
public class InvocationTracker(string model)
{
    /// <summary>模型名。先按部署配置兜底，StreamCoreAsync 解析运行时配置后更新（观测记录与实际调用一致）</summary>
    public string Model { get; set; } = model;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>会话 Id：由调用方在拿到 sessionId 后回填，供成本账本按会话归集</summary>
    public long? SessionId { get; set; }

    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? TotalTokens { get; set; }
    public int? FirstTokenMs { get; set; }
    public int ToolCalls { get; set; }
    public int RetrievedChunks { get; set; }
    public bool Success { get; set; } = true;
    public string? ErrorMessage { get; set; }

    public InvocationStats Snapshot(int totalMs) => new(
        Model, InputTokens, OutputTokens,
        TotalTokens ?? (InputTokens + OutputTokens),
        FirstTokenMs, totalMs, ToolCalls, RetrievedChunks);

    /// <summary>
    /// 落库前统一截断：按完整码点切（不切在 emoji 等代理对中间），码点数不超过 max，
    /// 与 PostgreSQL varchar 的字符数口径一致。观测列超宽会让整条记录落库失败，
    /// 而落库失败被 catch 吞掉时，观测恰好在你最需要它的那轮问答消失。
    /// </summary>
    public static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? string.Empty;
        var info = new System.Globalization.StringInfo(text);
        return info.LengthInTextElements <= max
            ? text
            : info.SubstringByTextElements(0, max);
    }
}

/// <summary>
/// 引用累积器：给检索片段编全局序号，让「答案里的 [n]」与「前端卡片序号」始终一致。
///
/// 三条不变量（调用方按位置取号，破坏任一条都会错位或崩）：
/// 1. 序号一经分配不再变动——重复命中的片段回填既有序号，不重新编号；
/// 2. 返回值与入参等长——即使整批都是重复命中，也要逐个给号；
/// 3. 并发安全——多个工具调用同时命中同一片段时只编一个号（见 <see cref="_gate"/>）。
/// </summary>
internal sealed class CitationAccumulator
{
    private const int ExcerptChars = 200;

    /// <summary>并行工具调用会同时进 <see cref="Add"/>：编号与字典必须成对更新，否则同片段可能拿到两个号。</summary>
    private readonly object _gate = new();

    private readonly List<Citation> _citations = [];
    private readonly Dictionary<long, int> _indexByChunk = [];

    /// <summary>引用快照（按编号顺序）。返回副本而非内部 list，避免读的过程中被并发写破坏。</summary>
    public IReadOnlyList<Citation> Citations
    {
        get
        {
            lock (_gate) return _citations.ToArray();
        }
    }

    /// <summary>累积引用并返回与 <paramref name="chunks"/> 等长的全局序号（1 起）。</summary>
    public List<int> Add(IEnumerable<RetrievedChunk> chunks)
    {
        // 先物化再进锁：入参可能是惰性序列，不在锁内枚举，避免把锁持有时间拖长
        var incoming = chunks as IReadOnlyList<RetrievedChunk> ?? chunks.ToList();
        var indexes = new List<int>(incoming.Count);

        lock (_gate)
        {
            foreach (var c in incoming)
            {
                if (_indexByChunk.TryGetValue(c.ChunkId, out var existing))
                {
                    indexes.Add(existing);
                    continue;
                }

                _citations.Add(new Citation(
                    c.ChunkId, c.DocumentId, c.FileName, c.Seq, c.Title,
                    InvocationTracker.Truncate(c.Content, ExcerptChars),
                    c.Score));
                _indexByChunk[c.ChunkId] = _citations.Count; // 1-based，与前端展示一致
                indexes.Add(_citations.Count);
            }
        }

        return indexes;
    }
}

/// <summary>
/// 证据拼装：把检索片段写成给模型看的文本。
/// 抽成独立类型是因为回答层评测要用同一份拼装——评测与线上各自复制一份，
/// 总有一天改了一边忘了另一边，评测结论就不再对应线上行为。
/// </summary>
/// <summary>
/// 检索证据的格式化口径。问答内置工具与 MCP Server 共用这一份，
/// 避免同一个知识库在两条接入路径上给出不同格式的片段与引用编号。
/// </summary>
public static class EvidenceFormatter
{
    public static string FormatChunk(RetrievedChunk c) =>
        $"【{c.FileName} · 第{c.Seq + 1}段{(string.IsNullOrEmpty(c.Title) ? "" : $" · {c.Title}")}】\n{c.Content}";

    public static string FormatResults(List<RetrievedChunk> chunks, List<int> indexes) => chunks.Count == 0
        ? "（知识库中未检索到相关内容）"
        : string.Join("\n\n---\n\n",
            chunks.Select((c, i) => $"[{indexes[i]}] {FormatChunk(c)}")) + "\n\n" +
            "（回答引用了某个片段的内容时，请在对应句子末尾标注该片段的 [序号]，如 [1]。没有引用的句子不要标注。）";
}

/// <summary>单次问答观测统计快照</summary>
public record InvocationStats(
    string Model,
    int? InputTokens,
    int? OutputTokens,
    int? TotalTokens,
    int? FirstTokenMs,
    int TotalMs,
    int ToolCalls,
    int RetrievedChunks);

/// <summary>
/// 工具循环计数器：在流水线最外层统计"内层模型被请求了几轮"。
/// FunctionInvokingChatClient 知道上限却不会告诉你到了上限——它静默结束流；
/// 这一层把轮数暴露出来，编排器才能在耗尽时给出明确的失败信号。
/// 每轮 = 一次内层请求（模型要么要求调工具，要么给出最终回答）。
/// </summary>
internal sealed class ToolLoopGuardClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public int Calls { get; private set; }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls++;
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            yield return update;
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        return base.GetResponseAsync(messages, options, cancellationToken);
    }
}

/// <summary>编排结果：流 + 追踪器（观测数据与流生命周期解耦，异常也不丢）</summary>
public record OrchestrationStream(
    IAsyncEnumerable<StreamDelta> Deltas,
    InvocationTracker Tracker);

/// <summary>
/// 问答编排器：MAF ChatClientAgent + 函数工具（知识库检索 / 台账查询）。
/// 权限由调用方解析后传入（accessibleKbIds，null = 管理员不过滤），
/// 工具闭包继承该范围，LLM 无法越权——AI 层不感知用户体系，保持纯粹。
/// 行为参数（提示词 / topK / 混合检索 / 重排 / 温度）来自 IRagSettingsProvider，后台可热更新。
/// </summary>
public interface IChatOrchestrator
{
    OrchestrationStream AskStreamAsync(
        List<long>? accessibleKbIds,
        ToolCaller caller,
        string question,
        List<long> requestedKbIds,
        IReadOnlyList<(ChatMessageRole Role, string Content)> history,
        ChatRequestOptions? options = null,
        IToolApprovalGate? approvalGate = null,
        CancellationToken ct = default);
}

public class ChatOrchestrator(
    IChatClient chatClient,
    IKnowledgeRetrievalService retrieval,
    ILedgerQueryService ledger,
    IKnowledgeBaseStore kbs,
    LlmOptions llmOptions,
    IRagSettingsProvider settingsProvider,
    ILlmSettingsProvider llmSettingsProvider,
    IAgentToolRegistry toolRegistry,
    IHttpToolExecutor toolExecutor,
    IQueryRewriter queryRewriter,
    IMcpClientToolProvider mcpToolProvider,
    BudgetGuard budgetGuard,
    ILogger<ChatOrchestrator> logger) : IChatOrchestrator
{
    public OrchestrationStream AskStreamAsync(
        List<long>? accessibleKbIds,
        ToolCaller caller,
        string question,
        List<long> requestedKbIds,
        IReadOnlyList<(ChatMessageRole Role, string Content)> history,
        ChatRequestOptions? options = null,
        IToolApprovalGate? approvalGate = null,
        CancellationToken ct = default)
    {
        // 初始模型名取部署默认；StreamCoreAsync 启动后会用运行时配置覆盖（见 ResolveChatModel）
        var modelName = llmOptions.Chat.ChatModel;
        var tracker = new InvocationTracker(modelName);
        return new OrchestrationStream(
            StreamCoreAsync(accessibleKbIds, caller, question, requestedKbIds, history,
                options, approvalGate, tracker, ct),
            tracker);
    }

    private async IAsyncEnumerable<StreamDelta> StreamCoreAsync(
        List<long>? accessibleKbIds,
        ToolCaller caller,
        string question,
        List<long> requestedKbIds,
        IReadOnlyList<(ChatMessageRole Role, string Content)> history,
        ChatRequestOptions? options,
        IToolApprovalGate? approvalGate,
        InvocationTracker tracker,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        // ---------- 0. 运行时配置 + 观测计时 ----------
        var settings = await settingsProvider.GetAsync(ct);
        var llmRuntime = await llmSettingsProvider.GetAsync(ct);
        // 观测模型名跟随运行时配置（llm.* 覆盖生效后，ai_invocation_logs 记录实际调用的模型）
        tracker.Model = LlmDefaults.ResolveChatModel(llmOptions, llmRuntime);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // ---------- 1. 权限范围（调用方已解析；这里只做指定库与可访问集求交） ----------
        List<long>? kbScope;
        if (requestedKbIds.Count > 0)
        {
            var scope = accessibleKbIds is null
                ? requestedKbIds
                : requestedKbIds.Where(accessibleKbIds.Contains).ToList();
            if (scope.Count == 0)
            {
                yield return new StreamDelta(DeltaKind.Error, "没有可访问的知识库，请联系管理员授权");
                yield break;
            }
            kbScope = scope;
        }
        else
        {
            // 未指定：限可访问全集（null = 管理员不过滤）
            kbScope = accessibleKbIds;
        }

        // ---------- 1.5 成本标签与预算闸 ----------
        // 整个问答期间（追问改写、主 Agent 循环）都带上同一组标签，
        // 让 MeteredChatClient 把每次模型调用归到这次问答的用户/会话/知识库范围。
        var kbScopeText = kbScope is null ? "all" : string.Join(",", kbScope);
        using var costScope = CostContext.Scope(new CostTags(
            CostCategory.Chat, caller.UserId, tracker.SessionId, kbScopeText));

        // 预算闸：发任何模型请求之前查当天已花金额，超限直接拒绝，不烧 token。
        // 与权限范围同源：按库限额时用求交后的 kbScope 计量。
        var budget = await budgetGuard.CheckAsync(kbScope, ct);
        if (!budget.Allowed)
        {
            tracker.Success = false;
            tracker.ErrorMessage = budget.Reason;
            yield return new StreamDelta(DeltaKind.Error, budget.Reason!);
            yield break;
        }

        // ---------- 2. 检索工具（调用即累积引用） ----------
        // 序号即引用编号：检索命中时给片段编全局序号 [n]，模型回答时标注 [n]，
        // 用户就能知道答案的哪句来自哪个片段。模型不守约不标注时，引用列表照常展示，只是没有精确对应——降级安全。
        var citationAcc = new CitationAccumulator();
        var kbDesc = await DescribeKbScopeAsync(kbScope, ct);
        var fields = await retrieval.GetFilterableFieldsAsync(kbScope, ct);
        var fieldDesc = MetadataFilterEngine.Describe(fields);

        // indexes 与 chunks 等长（CitationAccumulator 保证），所以可以按下标直接取号。
        // 拼装逻辑在 EvidenceFormatter——与回答层评测共用，口径不漂移
        var formatResults = EvidenceFormatter.FormatResults;

        var searchTool = AIFunctionFactory.Create(
            async (string question, string filters) =>
            {
                tracker.ToolCalls++;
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
                    var chunks = await retrieval.SearchAsync(
                        question, kbScope, settings.TopK, parsed, caller, ct);
                    tracker.RetrievedChunks += chunks.Count;
                    var indexes = citationAcc.Add(chunks);
                    return formatResults(chunks, indexes);
                }
                catch (ArgumentException ex)
                {
                    // 字段名/操作符未过白名单：把可读原因回给模型，不暴露堆栈
                    return $"错误：{ex.Message}";
                }
            },
            name: "search_knowledge",
            description: $"在用户有权访问的企业知识库中做语义检索，返回最相关的文档片段。{kbDesc} " +
                "filters 为 JSON 数组字符串，按客户自定义字段筛选文档，例如 " +
                "[{\"field\":\"contract_year\",\"op\":\"gte\",\"value\":\"2025\"}]；" +
                "op 仅支持 eq/contains/gt/gte/lt/lte；不需要过滤时必须传空字符串 \"\"。" +
                (settings.MetadataFilterEnabled ? fieldDesc : "（元数据过滤当前已关闭，请传空字符串）"));

        // ---------- 3. 台账查询工具（多条件 + 可选聚合） ----------
        var ledgerTool = AIFunctionFactory.Create(
            async (long kbId, string filters, string? aggregate = null, string? aggregate_field = null) =>
            {
                tracker.ToolCalls++;
                // kbId 也纳入权限校验（防 LLM 越权指定）
                if (kbScope is not null && !kbScope.Contains(kbId))
                    return "错误：无权访问该知识库的台账";

                try
                {
                    var parsedFilters = LedgerFilterParser.Parse(filters);
                    var ledgerFields = await ledger.GetLedgerFieldsAsync(kbId, ct);
                    if (ledgerFields.Count == 0)
                        return $"错误：知识库 {kbId} 没有台账数据（仅启用台账双轨的 Excel 库有）";

                    // 聚合：总数 / 合计 / 平均 / 最值由数据库来算，不让模型自己加
                    if (!string.IsNullOrWhiteSpace(aggregate))
                    {
                        var result = await ledger.AggregateAsync(
                            kbId, parsedFilters, aggregate, aggregate_field, caller, ct);
                        return FormatAggregate(result, aggregate.Trim(), aggregate_field);
                    }

                    var rows = await ledger.QueryAsync(kbId, parsedFilters, maxRows: 50, caller, ct);
                    if (rows.Count == 0) return "（台账中无匹配数据）";

                    var header = string.Join(" | ", ledgerFields);
                    var body = string.Join("\n", rows.Select(r =>
                        string.Join(" | ", ledgerFields.Select(f => r.TryGetValue(f, out var v) ? v : ""))));
                    return $"共 {rows.Count} 行（字段：{string.Join("、", ledgerFields)}）\n{header}\n{body}";
                }
                catch (System.Text.Json.JsonException)
                {
                    return "错误：filters 不是合法的 JSON，应为数组，例如 [{\"field\":\"金额\",\"op\":\"gt\",\"value\":\"1000\"}]。";
                }
                catch (ArgumentException ex)
                {
                    return $"错误：{ex.Message}";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // 用户断开，交给上层终止
                }
                catch (Exception ex)
                {
                    // 数据库或其他未预期异常：不让一次台账查询拖垮整轮问答
                    logger.LogWarning(ex, "台账查询失败 KbId={KbId}", kbId);
                    return "错误：台账查询失败，请稍后重试，或改用知识库检索";
                }
            },
            name: "query_ledger",
            description: "按条件精确查询 Excel 台账数据。filters 为 JSON 数组字符串，每项含 field/op/value，最多 8 个条件；" +
                "field 必须是台账真实列名；op 仅支持 eq/contains/gt/gte/lt/lte。" +
                "默认返回最多 50 行明细；需要总数、合计、平均值、最大最小值时传 aggregate（count/sum/avg/min/max），" +
                "sum/avg/min/max 需同时传 aggregate_field。适合查合同金额、设备编号、日期范围等精确数据。");

        // ---------- 4. MAF Agent（UseFunctionInvocation 自动执行工具调用） ----------
        // ToolLoopGuardClient 在流水线最外层数"内层模型被调用了几轮"——它是判定"工具循环耗尽"的依据。
        // 上限显式进配置中心（rag.tool_loop_max_iterations，默认 8），不依赖框架默认值 40：
        // 一轮一次完整的模型往返（输入含全部工具定义与历史），40 轮的空转成本不可接受，
        // 且依赖默认值意味着框架升级悄悄改行为时没有任何报警。
        var loopGuard = new ToolLoopGuardClient(chatClient);
        var agent = new ChatClientAgent(
            loopGuard.AsBuilder()
                .UseFunctionInvocation(configure: c =>
                    c.MaximumIterationsPerRequest = settings.ToolLoopMaxIterations)
                .Build(),
            // 网关可在配置允许时用请求里的 system 覆盖；默认仍由配置中心统一管控
            instructions: string.IsNullOrWhiteSpace(options?.SystemPrompt)
                ? settings.SystemPrompt
                : options.SystemPrompt,
            name: "SmartKB");

        var messages = new List<ChatMessage>();
        // 多轮历史（条数由调用方按配置中心的历史条数取好，这里不再二次截断）+ 预检索上下文 + 本轮问题
        foreach (var (role, content) in history)
            messages.Add(new ChatMessage(
                role == ChatMessageRole.User ? ChatRole.User : ChatRole.Assistant,
                content));

        // ---------- 4.5 预检索：先检索并注入上下文，省掉"LLM 决定调工具→工具执行→回到 LLM"的第一轮往返。
        // 预检索不加元数据过滤（此时还没解析用户意图），带筛选条件的精确问答由工具补充。
        // 有历史时先做追问改写："这个轴承的更换周期"这类追问单拿出来没有主体，拿原句去检索会偏。
        var retrievalQuery = settings.QueryRewriteEnabled
            ? await queryRewriter.RewriteAsync(question, history, ct)
            : question;
        if (!string.Equals(retrievalQuery, question, StringComparison.Ordinal))
            logger.LogInformation("追问已改写：{Original} → {Rewritten}", question, retrievalQuery);

        var preChunks = await retrieval.SearchAsync(retrievalQuery, kbScope, settings.TopK, null, caller, ct);
        tracker.RetrievedChunks += preChunks.Count;
        var preIndexes = citationAcc.Add(preChunks);
        messages.Add(new ChatMessage(ChatRole.User, $"[知识库预检索结果]\n{formatResults(preChunks, preIndexes)}"));
        messages.Add(new ChatMessage(ChatRole.User, question));

        // ---------- 4.8 配置化 HTTP 工具（后台登记，运行时注入） ----------
        // 单个工具加载/执行失败不能拖垮问答：执行器已把异常降级为文本，这里再兜一层加载异常。
        var tools = new List<AITool> { searchTool, ledgerTool };
        try
        {
            foreach (var def in await toolRegistry.GetEnabledForAsync(caller, ct))
            {
                // 与内置工具同名会让模型看到重复函数定义，直接跳过。
                // 保留名来自 ToolPolicy（与保存入口校验同源）；这里的跳过只是兜底防线——
                // 正常路径上配置化工具根本存不进保留名，能走到这说明是直改库绕过了校验。
                if (ToolPolicy.ConflictsWithBuiltIn(def.Name))
                {
                    logger.LogWarning("配置化工具 {Tool} 与内置工具重名，已跳过（可在后台工具列表看到冲突标记）", def.Name);
                    continue;
                }

                // 知识库范围隔离：工具限定了可用库时，与本次请求范围求交，无交集不注入。
                // kbScope 为 null 表示管理员且未指定范围，视为全量可用。
                if (def.AllowedKbIds is { Count: > 0 } allowed &&
                    !(kbScope is null || kbScope.Any(allowed.Contains)))
                    continue;

                tools.Add(new ConfiguredHttpToolFunction(
                    def, toolExecutor, () => tracker.ToolCalls++, approvalGate));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "配置化工具加载失败，本次问答改用内置工具");
        }

        // ---------- 4.9 外部 MCP Server 的工具（Mcp:ClientServers 声明，运行时注入） ----------
        // 与配置化 HTTP 工具一样，单个外部 Server 故障不能拖垮问答；
        // 保留名冲突、去重、超时与缓存都在 McpClientToolProvider 内处理。
        try
        {
            tools.AddRange(await mcpToolProvider.GetToolsAsync(ct));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "外部 MCP 工具加载失败，本次问答跳过");
        }

        var runOptions = new ChatClientAgentRunOptions
        {
            ChatOptions = new ChatOptions
            {
                Tools = tools,
                Temperature = options?.Temperature ?? settings.Temperature,
                MaxOutputTokens = options?.MaxOutputTokens ?? settings.MaxOutputTokens
            }
        };

        // ---------- 5. 流式输出（异常上抛由 Hub 处理；观测数据已实时写入 tracker，不丢） ----------
        var answer = new System.Text.StringBuilder();

        await foreach (var update in agent.RunStreamingAsync(messages, options: runOptions, cancellationToken: ct))
        {
            // token usage：OpenAI 兼容接口在流式末尾返回 UsageContent
            foreach (var usage in update.Contents.OfType<UsageContent>())
            {
                tracker.InputTokens = (int?)usage.Details.InputTokenCount ?? tracker.InputTokens;
                tracker.OutputTokens = (int?)usage.Details.OutputTokenCount ?? tracker.OutputTokens;
                tracker.TotalTokens = (int?)usage.Details.TotalTokenCount ?? tracker.TotalTokens;
            }

            var text = update.Text;
            if (string.IsNullOrEmpty(text)) continue;
            tracker.FirstTokenMs ??= (int)stopwatch.ElapsedMilliseconds; // TTFT
            answer.Append(text);
            yield return new StreamDelta(DeltaKind.Token, text);
        }

        // ---------- 6. 工具循环耗尽收场：框架到达 MaximumIterationsPerRequest 时静默结束流，
        // 不抛异常、不产文本——用户端表现为一个空回答，观测里 Success=true。
        // 空转的轮数只有对照 tracker.ToolCalls 才看得出来。这里把它变成明确的失败信号。
        if (ToolLoopExhausted(loopGuard.Calls, settings.ToolLoopMaxIterations, answer.ToString()))
        {
            tracker.Success = false;
            tracker.ErrorMessage = $"工具调用轮数达到上限（{settings.ToolLoopMaxIterations}），未生成回答";
            yield return new StreamDelta(DeltaKind.Error,
                "这次没有得出回答：模型反复调用工具，已在达到轮数上限时中止。请换个问法重试，若反复出现请联系管理员检查工具配置。");
            yield break;
        }

        if (citationAcc.Citations.Count > 0)
            yield return new StreamDelta(DeltaKind.Citations, string.Empty, citationAcc.Citations);

        yield return new StreamDelta(DeltaKind.Done, answer.ToString());
    }

    /// <summary>
    /// 工具循环是否耗尽：内层调用轮数超过上限（框架到达上限后多走一轮才停）且没有产出任何文本。
    /// 内层轮数 > 上限而 answer 为空，只有"耗尽"这一种解释——模型自己返回空文本不需要调工具。
    /// 抽成纯函数是为了单测锁定判定条件，收场文案与观测标记不在这里。
    /// </summary>
    internal static bool ToolLoopExhausted(int innerCalls, int maxIterations, string answerText) =>
        innerCalls > maxIterations && answerText.Length == 0;

    /// <summary>
    /// 把聚合结果写成给模型看的文本。字段里有一部分不是数字时如实说明，
    /// 让模型能告诉用户"合计只统计了数字行"，而不是报一个看起来完整的数。
    /// </summary>
    /// <summary>台账聚合结果格式化，问答内置工具与 MCP Server 共用。</summary>
    public static string FormatAggregate(LedgerAggregateResult r, string aggregate, string? field)
    {
        if (r.Rows == 0) return "（台账中无满足条件的数据）";

        var skipped = r.Rows - r.NumericRows;
        var note = skipped > 0 ? $"（另有 {skipped} 行该字段不是数字，未计入）" : string.Empty;

        if (aggregate.Equals(LedgerAggregates.Count, StringComparison.OrdinalIgnoreCase))
            return $"满足条件的台账共 {r.Rows} 行";

        var label = field ?? string.Empty;
        if (aggregate.Equals(LedgerAggregates.Sum, StringComparison.OrdinalIgnoreCase))
            return $"字段「{label}」在 {r.NumericRows} 行上的合计为 {FormatNumber(r.Sum)}{note}";
        if (aggregate.Equals(LedgerAggregates.Avg, StringComparison.OrdinalIgnoreCase))
            return $"字段「{label}」在 {r.NumericRows} 行上的平均值为 {FormatNumber(r.Avg)}{note}";
        if (aggregate.Equals(LedgerAggregates.Min, StringComparison.OrdinalIgnoreCase))
            return $"字段「{label}」的最小值为 {r.Min}{note}";
        return $"字段「{label}」的最大值为 {r.Max}{note}";
    }

    private static string FormatNumber(decimal? value) =>
        value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "0";

    /// <summary>把可访问的知识库列表写进工具描述，让模型知道检索范围</summary>
    private async Task<string> DescribeKbScopeAsync(List<long>? kbScope, CancellationToken ct)
    {
        if (kbScope is null)
            return "当前为管理员，可检索全部知识库。";
        if (kbScope.Count == 0)
            return "用户尚未被授权任何知识库。";

        var briefs = await kbs.ListBriefAsync(kbScope, ct);
        var names = briefs.Select(k => $"{k.Id}={k.Name}");
        return $"可检索的知识库：{string.Join("、", names)}。";
    }
}
