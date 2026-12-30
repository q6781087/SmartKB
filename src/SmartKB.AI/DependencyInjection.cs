using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartKB.AI.Chunking;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Embedding;
using SmartKB.Abstractions.Evaluation;
using SmartKB.Abstractions.Ingestion;
using SmartKB.Abstractions.Tools;
using SmartKB.AI.Embedding;
using SmartKB.AI.Ingestion;
using SmartKB.AI.Parsing;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.AI;

public static class DependencyInjection
{
    /// <summary>注册 AI 层：解析器、切分器、Embedding（按 Llm:Embedding:Mode 切换）、入库流水线与后台服务</summary>
    public static IServiceCollection AddAiInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        var llm = configuration.GetSection("Llm").Get<LlmOptions>() ?? new LlmOptions();
        services.AddSingleton(llm);

        // 解析器（按 DocType 分发）
        services.AddSingleton<IDocumentParser, DocxDocumentParser>();
        services.AddSingleton<IDocumentParser, PdfDocumentParser>();
        services.AddSingleton<IDocumentParser, XlsxDocumentParser>();
        services.AddSingleton<IDocumentParser>(sp =>
            new PlainTextDocumentParser(DocumentType.Txt));
        services.AddSingleton<IDocumentParser>(sp =>
            new PlainTextDocumentParser(DocumentType.Md));

        services.AddSingleton<TextChunker>();

        // OCR sidecar（可选，默认关闭；解析文本过少的 PDF 触发客户自备 OCR 服务）
        services.Configure<Parsing.OcrOptions>(configuration.GetSection("Ocr"));
        services.AddHttpClient("ocr", c =>
            c.Timeout = TimeSpan.FromSeconds(
                Math.Clamp(configuration.GetSection("Ocr").Get<Parsing.OcrOptions>()?.TimeoutSeconds ?? 60, 5, 300)));
        services.AddSingleton<Parsing.OcrBreaker>(sp =>
            new Parsing.OcrBreaker(
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Parsing.OcrOptions>>().Value.Breaker));
        services.AddSingleton<Parsing.IOcrClient, Parsing.HttpOcrClient>();

        // HttpClient 工厂（Chat 走 OpenAI SDK 自带客户端；Embedding 统一走这一个）
        services.AddHttpClient("llm-embedding");
        services.AddSingleton<IModelConnectionTester, ModelConnectionTester>();

        // 配置化 HTTP 工具：禁止自动跟随重定向，避免绕过 Tools:AllowedHosts 白名单
        services.AddHttpClient("agent-tools")
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false
            });

        // Embedding：Llm:Embedding:Mode 决定 Local / Online，两者统一走 OpenAI 兼容 /embeddings。
        // 与对话模型完全解耦，允许「在线聊天 + 本地嵌入」等任意组合。
        services.AddSingleton<IEmbeddingProvider, ConfiguredEmbeddingProvider>();

        // 入库流水线：队列模式按 SmartKB:QueueMode 切换（Memory=单实例默认；Database=多实例安全）
        var queueMode = QueueModeOptions.Resolve(configuration["SmartKB:QueueMode"]);
        services.AddSingleton<DocumentQueue>();
        services.AddSingleton<DatabaseDocumentQueue>();
        services.AddSingleton<IDocumentQueue>(sp => queueMode == QueueMode.Database
            ? sp.GetRequiredService<DatabaseDocumentQueue>()
            : sp.GetRequiredService<DocumentQueue>());
        services.AddScoped<IDocumentIngestionService, DocumentIngestionService>();
        services.AddHostedService<DocumentProcessingHost>();

        // ---------- 运行时配置（依赖倒置：接口在 Abstractions 层，实现在 Application 层） ----------
        // TryAdd：Application 先注册了 SettingsService（读 sys_settings）时用它，
        // 否则退化为静态默认，保证 AI 层可独立运行/单测。
        services.TryAddSingleton<IRagSettingsProvider>(
            StaticRagSettingsProvider.Default);
        services.TryAddSingleton<ILlmSettingsProvider>(
            StaticLlmSettingsProvider.Empty);

        // ---------- 重排（默认关闭；外部 API 失败自动降级启发式） ----------
        var rerankApi = new Retrieval.RerankApiOptions
        {
            BaseUrl = configuration["RAG:Rerank:Api:BaseUrl"] ?? "https://api.siliconflow.cn/v1",
            Model = configuration["RAG:Rerank:Api:Model"] ?? "BAAI/bge-reranker-v2-m3",
            ApiKey = configuration["RAG:Rerank:Api:ApiKey"] ?? string.Empty
        };
        services.AddSingleton(rerankApi);
        services.AddSingleton<Retrieval.HeuristicRerankProvider>();
        services.AddSingleton<Retrieval.ApiRerankProvider>();
        services.AddSingleton<Retrieval.IRerankProvider>(sp =>
            sp.GetRequiredService<Retrieval.HeuristicRerankProvider>());
        services.AddSingleton<Retrieval.IRerankProvider>(sp =>
            sp.GetRequiredService<Retrieval.ApiRerankProvider>());
        services.AddSingleton<Retrieval.IRerankService, Retrieval.RerankService>();

        services.AddSingleton<IEmbeddingProviderFactory, EmbeddingProviderFactory>();

        // ---------- 配置化 HTTP 工具（P2） ----------
        services.AddSingleton<Tools.AgentToolCache>();
        services.AddSingleton<IHttpToolExecutor, Tools.HttpToolExecutor>();
        // 审批请求与等待者：单例，跨 SignalR 方法调用保存状态
        services.AddSingleton<Tools.ApprovalBroker>();
        services.AddScoped<Tools.IAgentToolRegistry, Tools.AgentToolRegistry>();
        // 业务层只需要「缓存失效」这一最小能力面，复用同一实例避免双份缓存
        services.AddScoped<IAgentToolCacheInvalidator>(sp =>
            sp.GetRequiredService<Tools.IAgentToolRegistry>() as IAgentToolCacheInvalidator
            ?? throw new InvalidOperationException("AgentToolRegistry 必须实现 IAgentToolCacheInvalidator。"));

        // ---------- 外部 MCP Server 工具（默认空配置，不接入任何外部依赖） ----------
        services.Configure<McpOptions>(configuration.GetSection(McpOptions.SectionName));
        services.AddSingleton<Mcp.IMcpClientToolProvider, Mcp.McpClientToolProvider>();

        // ---------- 成本账本与预算闸 ----------
        services.Configure<Cost.CostOptions>(configuration.GetSection(Cost.CostOptions.SectionName));
        services.AddSingleton<Cost.BudgetGuard>();
        services.AddSingleton<Cost.CostReportService>();

        // ---------- 问答编排 ----------
        // IChatClient 最外层是统一记账包装：所有模型调用（问答/改写/评测/裁判/连通测试）
        // 都经它落一条 ai_cost_entries，再穿透到可切换包装（按 llm.chat.* 热切模型）。
        services.AddSingleton<IChatClient>(sp =>
        {
            var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
            var costOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Cost.CostOptions>>();
            var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Cost.MeteredChatClient>>();

            async Task RecordAsync(AiCostEntry entry, CancellationToken ct)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (scope.ServiceProvider.GetService<ICostStore>() is not { } store) return;
                store.Add(entry);
                await store.SaveChangesAsync(ct);
            }

            Cost.ModelPriceRule? ResolvePrice(string model, DateTime atUtc) =>
                Cost.CostCalculator.Resolve(costOptions.Value.Pricing, model, atUtc);

            return new Cost.MeteredChatClient(
                new Chat.SwitchableChatClient(scopeFactory, llm),
                RecordAsync,
                ResolvePrice,
                llm.Chat.ChatModel,
                logger);
        });
        services.AddScoped<Retrieval.IKnowledgeRetrievalService, Retrieval.KnowledgeRetrievalService>();
        services.AddScoped<Retrieval.ILedgerQueryService, Retrieval.LedgerQueryService>();
        services.AddScoped<Agent.IChatOrchestrator, Agent.ChatOrchestrator>();
        // 追问改写：依赖单例 IChatClient，无状态
        services.AddSingleton<Agent.IQueryRewriter, Agent.QueryRewriter>();

        // ---------- 评测 ----------
        // 检索层评测：纯函数判分，不走 LLM——确定性指标不花钱也不抖动
        services.AddScoped<IEvalRunner, Evaluation.EvalRunner>();
        // 回答层评测：固定证据生成答案 + 两层判分（关键词确定性 + LLM 裁判）。
        // 裁判复用同一个可切换 IChatClient——评测的模型与被评的模型始终是部署里那一个
        services.AddScoped<IAnswerJudge, Evaluation.LlmAnswerJudge>();
        services.AddScoped<IAnswerEvalRunner, Evaluation.AnswerEvalRunner>();

        return services;
    }
}
