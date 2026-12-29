namespace SmartKB.AI.Cost;

/// <summary>调用类别：拆解「一次问答到底烧了几次模型调用」的口径</summary>
public static class CostCategory
{
    public const string Chat = "chat";
    public const string Rewrite = "rewrite";
    public const string EvalAnswer = "eval_answer";
    public const string EvalJudge = "eval_judge";
    public const string Unknown = "unknown";
}

/// <summary>
/// 一次模型调用的上下文标签，用 AsyncLocal 沿调用链传递，避免给每个 IChatClient 调用点加参数。
/// 覆盖问答主链路、追问改写、评测生成、LLM 裁判、模型连通测试——它们最终都走同一个 IChatClient。
/// 注意：AsyncLocal 在 await 与 IAsyncEnumerable 迭代间随 ExecutionContext 流动，
/// 但用 using 作用域包住，退出即恢复，绝不泄漏到后续请求。
/// </summary>
public sealed record CostTags(
    string Category = CostCategory.Unknown,
    long? UserId = null,
    long? SessionId = null,
    string? KnowledgeBaseScope = null);

public static class CostContext
{
    private static readonly AsyncLocal<CostTags?> Current = new();

    public static CostTags Tags => Current.Value ?? new CostTags();

    /// <summary>进入一个带标签的作用域，退出时精确恢复上一个标签（支持嵌套）</summary>
    public static IDisposable Scope(CostTags tags)
    {
        var previous = Current.Value;
        Current.Value = tags;
        return new Restore(previous);
    }

    /// <summary>在当前标签基础上覆盖部分字段（不改动未指定字段），用于嵌套调用。</summary>
    public static IDisposable Override(
        string? category = null,
        long? userId = null,
        long? sessionId = null,
        string? knowledgeBaseScope = null)
    {
        var prev = Tags;
        return Scope(prev with
        {
            Category = category ?? prev.Category,
            UserId = userId ?? prev.UserId,
            SessionId = sessionId ?? prev.SessionId,
            KnowledgeBaseScope = knowledgeBaseScope ?? prev.KnowledgeBaseScope
        });
    }

    private sealed class Restore(CostTags? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
