using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.AI.Cost;

namespace SmartKB.AI.Agent;

/// <summary>追问改写：把依赖上文的追问，改写成可以单独拿去检索的问题</summary>
public interface IQueryRewriter
{
    /// <summary>
    /// 有对话历史时改写追问。没有历史、改写失败或结果不可用时，原样返回 question——
    /// 改写只是增强，不能因为它让本轮问答失败。
    /// </summary>
    Task<string> RewriteAsync(
        string question,
        IReadOnlyList<(ChatMessageRole Role, string Content)> history,
        CancellationToken ct = default);
}

/// <summary>
/// 追问改写器。一次很小的模型调用：不带工具、温度 0、输出上限很低、超时很短。
/// 只在对话有历史时才调用；第一问直接用原句。
/// </summary>
public sealed class QueryRewriter(IChatClient chatClient, ILogger<QueryRewriter> logger) : IQueryRewriter
{
    public const int TimeoutSeconds = 8;
    public const int MaxOutputTokens = 200;
    public const int MaxHistoryMessages = 6;
    public const int MaxHistoryMessageChars = 1000;
    public const int MaxResultLength = 500;

    public static readonly string Prompt = """
        你负责把对话里的追问改写成一个独立的问题，用于知识库检索。
        规则：
        1. 把指代和省略补全，让问题不看上文也能读懂。
        2. 只补理解问题必需的信息，不添加新的条件，不扩展成别的问题。
        3. 最后一个问题如果本身已经完整，原样输出。
        4. 只输出改写后的问题本身，不要解释，不要引号，不要回答它。
        """;

    public async Task<string> RewriteAsync(
        string question,
        IReadOnlyList<(ChatMessageRole Role, string Content)> history,
        CancellationToken ct = default)
    {
        if (history.Count == 0) return question;

        var messages = new List<ChatMessage> { new(ChatRole.System, Prompt) };
        foreach (var (role, content) in history.TakeLast(MaxHistoryMessages))
        {
            messages.Add(new ChatMessage(
                role == ChatMessageRole.User ? ChatRole.User : ChatRole.Assistant,
                Truncate(content, MaxHistoryMessageChars)));
        }
        messages.Add(new ChatMessage(ChatRole.User, $"最后的问题：{question}"));

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            // 改写是问答链路里的另一次模型调用，单独标记类别，让账本拆得出「这一问花了几次钱」
            using var costScope = CostContext.Override(category: CostCategory.Rewrite);

            var response = await chatClient.GetResponseAsync(messages, new ChatOptions
            {
                Temperature = 0f,
                MaxOutputTokens = MaxOutputTokens
            }, cts.Token);

            var text = Clean(response.Text);
            if (text.Length == 0)
            {
                logger.LogDebug("追问改写结果不可用，沿用原句检索");
                return question;
            }
            return text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 用户断开连接，交给上层终止
        }
        catch (Exception ex)
        {
            // 超时、模型报错、配置缺失等：一律回退原句
            logger.LogWarning(ex, "追问改写失败，沿用原句检索");
            return question;
        }
    }

    /// <summary>
    /// 整理模型输出：只接受单行，去掉可能带上的引号和"问题："之类的前缀。
    /// 多行、超过长度上限或清理后为空的，视为不可用，返回空串。
    /// </summary>
    internal static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var line = text.Trim();
        if (line.Contains('\n') || line.Contains('\r')) return string.Empty;

        foreach (var prefix in new[] { "问题：", "问题:", "改写后：", "改写后:", "改写：", "改写:", "独立问题：", "独立问题:" })
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                line = line[prefix.Length..];
                break;
            }
        }

        line = line.Trim().Trim('"', '“', '”', '「', '」', '`', '\'').Trim();
        return line.Length > MaxResultLength ? string.Empty : line;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
