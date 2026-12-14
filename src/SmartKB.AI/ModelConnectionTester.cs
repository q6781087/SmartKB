using System.ClientModel;
using System.Net;
using Microsoft.Extensions.AI;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Chat;
using SmartKB.AI.Embedding;

namespace SmartKB.AI;

public sealed class ModelConnectionTester(IHttpClientFactory clients) : IModelConnectionTester
{
    public async Task<ModelProbeOutcome> TestAsync(string kind, LlmOptions options, CancellationToken ct)
    {
        try
        {
            if (kind == "embedding")
            {
                var provider = new OpenAiEmbeddingProvider(clients, options);
                await provider.EmbedBatchAsync(["SmartKB 模型连接测试"], ct);
                return ModelProbeOutcome.Success;
            }

            using var client = ChatClientFactory.Create(options);
            var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Reply OK")],
                new ChatOptions { MaxOutputTokens = 8 }, ct);
            return string.IsNullOrWhiteSpace(response.Text) ? ModelProbeOutcome.EmptyChat : ModelProbeOutcome.Success;
        }
        catch (EmbeddingResponseException ex)
        {
            return ex.Code == "dimension_mismatch"
                ? ModelProbeOutcome.DimensionMismatch : ModelProbeOutcome.InvalidEmbedding;
        }
        catch (ClientResultException ex)
        {
            // 隔离 SDK 异常，应用层只接收状态码。
            throw new HttpRequestException("模型服务请求失败", null, (HttpStatusCode)ex.Status);
        }
    }
}
