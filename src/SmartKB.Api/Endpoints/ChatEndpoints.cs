using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Api.Audit;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 问答会话管理（流式问答走 /hubs/chat）。
/// 对应迁移前的 <c>ChatsController</c>，路由、状态码与响应体均不变：
///   GET    /api/chats                 我的会话列表
///   POST   /api/chats                 新建会话
///   GET    /api/chats/{id}/messages   会话历史消息
///   DELETE /api/chats/{id}            删除会话（204 无 body）
/// </summary>
public static class ChatEndpoints
{
    public static IEndpointRouteBuilder MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/chats")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("", GetSessions);
        group.MapPost("", Create);
        group.MapGet("/{id:long}/messages", GetMessages);
        group.MapDelete("/{id:long}", Delete);

        return app;
    }

    private static async Task<IResult> GetSessions(ClaimsPrincipal user, IChatService chat)
        => Results.Ok(await chat.GetSessionsAsync(user.GetUserId()));

    private static async Task<IResult> Create(
        [FromBody] CreateSessionRequest request, ClaimsPrincipal user, IChatService chat)
        => Results.Ok(await chat.CreateSessionAsync(user.GetUserId(), request));

    private static async Task<IResult> GetMessages(long id, ClaimsPrincipal user, IChatService chat)
        => Results.Ok(await chat.GetMessagesAsync(user.GetUserId(), id));

    private static async Task<IResult> Delete(long id, ClaimsPrincipal user, IChatService chat)
    {
        await chat.DeleteSessionAsync(user.GetUserId(), id);
        return Results.NoContent();
    }
}
