using System.Text.Json;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Chat;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Services;

/// <summary>问答会话与消息持久化（流式回答内容由 Hub 写入）</summary>
public interface IChatService
{
    Task<ChatSessionDto> CreateSessionAsync(long userId, CreateSessionRequest request);
    Task<List<ChatSessionDto>> GetSessionsAsync(long userId);
    Task<List<ChatMessageDto>> GetMessagesAsync(long userId, long sessionId);
    Task DeleteSessionAsync(long userId, long sessionId);

    /// <summary>写用户消息并返回（流式开始前调用）</summary>
    Task<ChatMessage> AddUserMessageAsync(long userId, long sessionId, string content);

    /// <summary>取最近 historyTake 条历史（供编排器组装多轮上下文）</summary>
    Task<List<(ChatMessageRole Role, string Content)>> GetHistoryAsync(long sessionId, int historyTake = 8);

    /// <summary>流式结束后落库回答 + 引用</summary>
    Task SaveAssistantMessageAsync(long sessionId, string answer, IReadOnlyList<Citation>? citations);

    /// <summary>会话归属校验（非本人会话直接拒绝）</summary>
    Task<ChatSession> GetOwnedSessionAsync(long userId, long sessionId);

    /// <summary>引用序列化为 JSON（与前端约定结构）</summary>
    string SerializeCitations(IReadOnlyList<Citation> citations);
}

public class ChatService(IChatStore store) : IChatService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<ChatSessionDto> CreateSessionAsync(long userId, CreateSessionRequest request)
    {
        var session = new ChatSession
        {
            UserId = userId,
            Title = string.IsNullOrWhiteSpace(request.Title) ? "新会话" : request.Title.Trim()
        };
        store.AddSession(session);
        await store.SaveChangesAsync();
        return ToDto(session);
    }

    public async Task<List<ChatSessionDto>> GetSessionsAsync(long userId) =>
        (await store.ListSessionsAsync(userId))
        .Select(ToDto)
        .ToList();

    public async Task<List<ChatMessageDto>> GetMessagesAsync(long userId, long sessionId)
    {
        _ = await GetOwnedSessionAsync(userId, sessionId);
        return (await store.ListMessagesAsync(sessionId))
            .Select(m => new ChatMessageDto(m.Id, m.Role, m.Content, m.CitationsJson, m.CreatedAt))
            .ToList();
    }

    public async Task DeleteSessionAsync(long userId, long sessionId)
    {
        var session = await GetOwnedSessionAsync(userId, sessionId);
        store.RemoveSession(session); // 级联删除消息
        await store.SaveChangesAsync();
    }

    public async Task<ChatMessage> AddUserMessageAsync(long userId, long sessionId, string content)
    {
        var session = await GetOwnedSessionAsync(userId, sessionId);
        var message = new ChatMessage
        {
            SessionId = sessionId,
            Role = ChatMessageRole.User,
            Content = content
        };
        store.AddMessage(message);
        session.LastActiveAt = DateTime.UtcNow;
        await store.SaveChangesAsync();
        return message;
    }

    public async Task<List<(ChatMessageRole Role, string Content)>> GetHistoryAsync(
        long sessionId, int historyTake = 8)
    {
        // 条数由配置中心决定（Hub 传入），这里只做范围保护
        var take = Math.Clamp(historyTake, 1, 100);

        var ordered = (await store.ListRecentMessagesAsync(sessionId, take))
            .OrderBy(m => m.Id)
            .ToList();

        // 历史以助手消息开头时丢掉它：没有对应的提问，模型无法判断它在回答什么
        while (ordered.Count > 0 && ordered[0].Role == ChatMessageRole.Assistant)
            ordered.RemoveAt(0);

        return ordered.Select(m => (m.Role, m.Content)).ToList();
    }

    public async Task SaveAssistantMessageAsync(
        long sessionId, string answer, IReadOnlyList<Citation>? citations)
    {
        store.AddMessage(new ChatMessage
        {
            SessionId = sessionId,
            Role = ChatMessageRole.Assistant,
            Content = answer,
            CitationsJson = citations is { Count: > 0 } ? SerializeCitations(citations) : null
        });
        await store.SaveChangesAsync();
    }

    public async Task<ChatSession> GetOwnedSessionAsync(long userId, long sessionId) =>
        await store.FindOwnedSessionAsync(userId, sessionId)
        ?? throw new BusinessRuleException("会话不存在或无权访问");

    public string SerializeCitations(IReadOnlyList<Citation> citations) =>
        JsonSerializer.Serialize(citations.Select(c => new CitationDto(
            c.ChunkId, c.DocumentId, c.FileName, c.Seq, c.Title, c.Excerpt, c.Score)), JsonOpts);

    private static ChatSessionDto ToDto(ChatSession s) =>
        new(s.Id, s.Title, s.CreatedAt, s.LastActiveAt);
}
