using HandlerR.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using SmartKB.AI.Agent;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.AI.Tools;
using SmartKB.Api;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.Permissions;
using SmartKB.Application.Services;
using SmartKB.Application.Common;

namespace SmartKB.Api.Hubs;

/// <summary>
/// 问答流式 Hub。
/// 客户端 → 服务端：Ask(sessionId, kbIds, question)
/// 服务端 → 客户端：token（增量文本）/ citations（引用）/ done（完整回答 + sessionId）/ error
/// 认证：JWT 通过 query string ?access_token=... 传递（WebSocket 无自定义 header）
/// 观测：每次问答结束（成功/失败/断连）落一条 ai_invocation_logs
/// </summary>
[Authorize]
public class ChatHub(
    IChatOrchestrator orchestrator,
    IChatService chat,
    ISender sender,
    IRagSettingsProvider ragSettings,
    IAiUsageService aiUsage,
    ApprovalBroker approvals,
    IServiceScopeFactory scopeFactory) : Hub
{
    /// <summary>回答没有正常完成时，写进历史的占位消息</summary>
    public const string IncompleteAnswerText = "（本次回答未完成，请重新提问）";

    public async Task Ask(long? sessionId, List<long> kbIds, string question)
    {
        InvocationTracker? tracker = null;
        ApprovalGate? approvalGate = null;
        var answered = false;
        try
        {
            var userId = Context.User!.GetUserId();

            if (string.IsNullOrWhiteSpace(question))
            {
                await Clients.Caller.SendAsync("error", "问题不能为空");
                return;
            }

            // 1. 会话：未指定则自动创建（标题取问题前 30 字）
            if (sessionId is null or <= 0)
            {
                var created = await chat.CreateSessionAsync(userId,
                    new CreateSessionRequest(question.Length > 30 ? question[..30] : question));
                sessionId = created.Id;
            }
            else
            {
                _ = await chat.GetOwnedSessionAsync(userId, sessionId.Value); // 归属校验
            }

            // 2. 历史上下文（在写入本轮消息之前取，避免重复）；条数来自配置中心
            var settings = await ragSettings.GetAsync(Context.ConnectionAborted);
            var history = await chat.GetHistoryAsync(sessionId.Value, settings.HistoryMessages);

            // 3. 权限解析（编排器与工具闭包继承该范围，LLM 无法越权）
            var accessible = await sender.SendAsync(new GetAccessibleKbIdsQuery(userId), Context.ConnectionAborted);

            // 4. 用户消息落库
            await chat.AddUserMessageAsync(userId, sessionId.Value, question.Trim());

            await Clients.Caller.SendAsync("session", sessionId.Value);

            // 5. 流式编排 → 打字机推送（tracker 与流生命周期解耦，异常也不丢观测数据）
            // 审批门绑定当前连接：工具需要确认时，请求只推给发起问答的人，回传也只认这个人。
            // 审计用独立 scope：审批回调发生在后台任务里，本 Hub 的 scoped DbContext 已不可用。
            approvalGate = new ApprovalGate(
                approvals, userId.ToString(),
                req => Clients.Caller.SendAsync("approval_request", req),
                sessionId.Value,
                Context.User?.Identity?.Name,
                RecordApprovalAudit);
            var orchestration = orchestrator.AskStreamAsync(
                accessible,
                new ToolCaller(userId, Context.User!.IsAdmin()),
                question.Trim(), kbIds ?? [], history,
                options: null, approvalGate: approvalGate, ct: Context.ConnectionAborted);
            tracker = orchestration.Tracker;
            tracker.SessionId = sessionId;

            await foreach (var delta in orchestration.Deltas)
            {
                switch (delta.Kind)
                {
                    case DeltaKind.Token:
                        await Clients.Caller.SendAsync("token", delta.Text);
                        break;

                    case DeltaKind.Citations:
                        await Clients.Caller.SendAsync("citations",
                            delta.Citations?.Select(c => new CitationDto(
                                c.ChunkId, c.DocumentId, c.FileName, c.Seq,
                                c.Title, c.Excerpt, c.Score)));
                        break;

                    case DeltaKind.Done:
                        answered = true;
                        await chat.SaveAssistantMessageAsync(
                            sessionId.Value, delta.Text, delta.Citations);
                        await Clients.Caller.SendAsync("done", new
                        {
                            sessionId = sessionId.Value,
                            answer = delta.Text
                        });
                        break;

                    case DeltaKind.Error:
                        tracker.Success = false;
                        tracker.ErrorMessage = delta.Text;
                        await Clients.Caller.SendAsync("error", delta.Text);
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开：不推错误，但照常落观测（Success 保持 true，回答被截断由 token 数体现）
            if (tracker is not null) tracker.ErrorMessage = "客户端断开连接";
        }
        catch (BusinessRuleException ex)
        {
            if (tracker is not null) { tracker.Success = false; tracker.ErrorMessage = ex.Message; }
            await Clients.Caller.SendAsync("error", ex.Message);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "问答流式处理异常 SessionId={SessionId}", sessionId);
            if (tracker is not null) { tracker.Success = false; tracker.ErrorMessage = ex.Message; }
            await Clients.Caller.SendAsync("error", "服务处理异常，请稍后重试");
        }
        finally
        {
            // 这一轮遗留的审批请求作废：否则拿到 requestId 的人还能在问答结束后替用户点确认
            approvalGate?.CancelAll();

            // 回答没有正常完成（报错 / 异常 / 客户端断开）时补一条助手消息。
            // 否则这一轮的用户消息会孤零零留在历史里：用户重问一遍，下一轮的历史里就有两句一样的问题。
            if (!answered && tracker is not null && sessionId is > 0)
            {
                try
                {
                    await chat.SaveAssistantMessageAsync(sessionId.Value, IncompleteAnswerText, null);
                }
                catch (Exception saveEx)
                {
                    Serilog.Log.Warning(saveEx, "未完成回答的占位消息写入失败 SessionId={SessionId}", sessionId);
                }
            }

            // 观测落库：任何路径（成功/业务错/异常/断连）都记一条
            if (tracker is not null && sessionId is > 0)
            {
                try
                {
                    await aiUsage.LogAsync(new AiInvocationLog
                    {
                        SessionId = sessionId.Value,
                        UserId = Context.User!.GetUserId(),
                        Model = tracker.Model,
                        Question = InvocationTracker.Truncate(question, 200),
                        InputTokens = tracker.InputTokens,
                        OutputTokens = tracker.OutputTokens,
                        TotalTokens = tracker.TotalTokens ?? tracker.InputTokens + tracker.OutputTokens,
                        FirstTokenMs = tracker.FirstTokenMs,
                        TotalMs = (int)(DateTimeOffset.UtcNow - tracker.StartedAt).TotalMilliseconds,
                        ToolCalls = tracker.ToolCalls,
                        RetrievedChunks = tracker.RetrievedChunks,
                        Success = tracker.Success,
                        ErrorMessage = InvocationTracker.Truncate(tracker.ErrorMessage, 500),
                    });
                }
                catch (Exception logEx)
                {
                    Serilog.Log.Warning(logEx, "AI 调用观测落库失败 SessionId={SessionId}", sessionId);
                }
            }
        }
    }

    /// <summary>
    /// 用户在前端点了"允许 / 拒绝"后回传。请求与发起问答的用户绑定，别人点了无效。
    /// 返回 false 表示请求已过期或不属于当前用户。
    /// </summary>
    public Task<bool> Approve(string requestId, bool approved)
    {
        var userId = Context.User!.GetUserId();
        return Task.FromResult(approvals.Decide(requestId, approved, userId.ToString()));
    }

    /// <summary>
    /// 审批落库。由 broker 在后台任务中调用，因此必须自己开 scope：
    /// Hub 的 scoped 服务在推送/后台回调时生命周期已结束，不能复用。
    /// 这里不做 try-catch——broker 侧已吞掉异常，审计失败不能影响审批决定。
    /// </summary>
    private async Task RecordApprovalAudit(ToolApprovalDecision decision)
    {
        using var scope = scopeFactory.CreateScope();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        await audit.RecordApprovalAsync(new ToolApprovalLog
        {
            RequestId = decision.RequestId,
            SessionId = decision.SessionId,
            UserId = decision.UserId,
            UserName = decision.UserName,
            ToolName = decision.ToolName,
            Summary = decision.Summary,
            Decision = decision.Decision
        });
    }
}
