using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;
using SmartKB.Abstractions.Configuration;

namespace SmartKB.AI.Chat;

/// <summary>
/// 按 Llm:Chat:Mode 构建 IChatClient。
/// Local（Ollama / Foundry Local）与 Online（智谱 / Agnes 等）均为 OpenAI 兼容协议，
/// 统一走 OpenAI SDK；区别只在 ApiKey 是否必配。
/// </summary>
public static class ChatClientFactory
{
    public static IChatClient Create(LlmOptions options)
    {
        var chat = options.Chat;
        var online = !LlmModes.IsLocal(chat.Mode);

        if (online && string.IsNullOrWhiteSpace(chat.ApiKey))
            throw new InvalidOperationException(
                "Llm:Chat:ApiKey 未配置（应通过环境变量 Llm__Chat__ApiKey 注入）");

        // 本地服务通常不校验 Key，但部分 SDK 拒绝空字符串，用占位值兜底
        var key = string.IsNullOrWhiteSpace(chat.ApiKey) ? "ollama" : chat.ApiKey.Trim();

        var client = new OpenAIClient(
            new ApiKeyCredential(key),
            new OpenAIClientOptions { Endpoint = new Uri(OpenAiEndpoint.Normalize(chat.BaseUrl)) });

        return client.GetChatClient(chat.ChatModel).AsIChatClient();
    }
}
