using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SmartKB.Abstractions.Domain.Entities;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SmartKB.AI.Cost;

/// <summary>
/// 包在最外层 IChatClient 上的统一记账客户端：所有模型调用（问答主循环、追问改写、
/// 评测生成、LLM 裁判、模型连通测试）都经它，把每次调用记一条 ai_cost_entries。
/// 与 ai_invocation_logs 分工：后者记「一次问答」的观测，本账本记「一次模型调用」的钱。
///
/// 记账是旁路：无论 recorder 抛什么错，都不改变主调用链的返回值或异常，
/// 避免账本故障拖垮问答（与既有观测落库失败只记日志的口径一致）。
/// </summary>
public sealed class MeteredChatClient(
    IChatClient inner,
    Func<AiCostEntry, CancellationToken, Task>? recorder = null,
    Func<string, DateTime, ModelPriceRule?>? priceResolver = null,
    string? fallbackModel = null,
    ILogger<MeteredChatClient>? logger = null) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<AiChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var tags = CostContext.Tags;
        var sw = Stopwatch.StartNew();
        ChatResponse? response = null;
        try
        {
            response = await base.GetResponseAsync(messages, options, cancellationToken);
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordAsync(tags, ResolveModel(response?.ModelId, options?.ModelId), null, null, null,
                sw.ElapsedMilliseconds, false, CancellationToken.None);
            throw;
        }
        finally
        {
            // 成功路径在 finally 里落账（response 已赋值）；异常路径上面已记，不重复
            if (response is not null)
            {
                var usage = response.Usage;
                await RecordAsync(tags, ResolveModel(response.ModelId, options?.ModelId),
                    usage?.InputTokenCount, usage?.OutputTokenCount, usage?.TotalTokenCount,
                    sw.ElapsedMilliseconds, true, CancellationToken.None);
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<AiChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tags = CostContext.Tags;
        var sw = Stopwatch.StartNew();
        UsageDetails? usage = null;
        string? seenModel = null;
        var succeeded = false;

        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                seenModel ??= update.ModelId;
                // UsageContent 通常在流的最后一条；取最后一条非空的汇总
                foreach (var content in update.Contents)
                {
                    if (content is UsageContent uc && uc.Details is { } d)
                        usage = d;
                }
                yield return update;
            }
            succeeded = true;
        }
        finally
        {
            // 断连/取消也算一次调用（已经发出了模型请求），尽力记下已收到的 usage
            await RecordAsync(tags, ResolveModel(seenModel, options?.ModelId),
                usage?.InputTokenCount, usage?.OutputTokenCount, usage?.TotalTokenCount,
                sw.ElapsedMilliseconds, succeeded, CancellationToken.None);
        }
    }

    private string ResolveModel(string? fromResponse, string? fromOptions) =>
        FirstNonEmpty(fromResponse, fromOptions, fallbackModel) ?? "unknown";

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c)) return c;
        return null;
    }

    private static int? ToInt(long? v) => v is null ? null : (int)Math.Clamp(v.Value, 0, int.MaxValue);

    private async Task RecordAsync(
        CostTags tags, string model, long? input, long? output, long? total,
        long durationMs, bool success, CancellationToken ct)
    {
        if (recorder is null) return;
        try
        {
            var inp = ToInt(input);
            var outp = ToInt(output);
            var entry = new AiCostEntry
            {
                Category = tags.Category,
                Model = model,
                UserId = tags.UserId,
                SessionId = tags.SessionId,
                KnowledgeBaseScope = tags.KnowledgeBaseScope,
                InputTokens = inp,
                OutputTokens = outp,
                TotalTokens = ToInt(total) ?? (inp is not null && outp is not null ? inp + outp : null),
                DurationMs = durationMs <= int.MaxValue ? (int)durationMs : int.MaxValue,
                Success = success,
                CreatedAt = DateTime.UtcNow
            };
            CostCalculator.Apply(entry, priceResolver?.Invoke(model, DateTime.UtcNow));
            await recorder(entry, ct);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "成本账本落库失败 Model={Model} Category={Category}", model, tags.Category);
        }
    }
}
