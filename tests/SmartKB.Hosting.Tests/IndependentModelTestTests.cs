using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Aspire.Hosting.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SmartKB.Application.Dtos;

namespace SmartKB.Hosting.Tests;

[Collection("Hosting")]
[Trait("Category", "Hosting")]
public class IndependentModelTestTests(AppHostFixture fixture)
{
    // 对话测试等待响应时，嵌入测试可独立完成。两者使用各自的密钥，均不保存配置。
    [Fact]
    public async Task EmbeddingTest_CompletesDuringChatWithIndependentKeysAndNoPersistence()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var mock = builder.Build();
        var chatArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishChat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? chatKey = null, embeddingKey = null;
        mock.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            chatKey = context.Request.Headers.Authorization;
            using var request = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var model = request.RootElement.GetProperty("model").GetString();
            if (model == "denied-chat") return Results.Json(new
            {
                error = new { message = "UPSTREAM-SHOULD-NOT-LEAK", type = "authentication_error" }
            }, statusCode: 401);
            chatArrived.TrySetResult();
            await finishChat.Task.WaitAsync(context.RequestAborted);
            return Results.Json(new
            {
                id = "chatcmpl-test", @object = "chat.completion", created = 1700000000, model,
                choices = new[] { new { index = 0, message = new { role = "assistant", content = "OK" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 2, completion_tokens = 1, total_tokens = 3 }
            });
        });
        mock.MapPost("/v1/embeddings", (HttpContext context) =>
        {
            embeddingKey = context.Request.Headers.Authorization;
            return Results.Json(new { data = new[] { new { index = 0, embedding = Enumerable.Repeat(0.1f, 1024).ToArray() } } });
        });
        await mock.StartAsync(ct);
        using var client = fixture.App.CreateHttpClient("api", "http");
        using var login = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = AppHostFixture.AdminPassword }, ct);
        login.EnsureSuccessStatusCode();
        using var loginBody = await login.Content.ReadFromJsonAsync<JsonDocument>(ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginBody!.RootElement.GetProperty("token").GetString());
        using var before = await client.GetFromJsonAsync<JsonDocument>("/api/settings", ct);
        var endpoint = mock.Urls.Single() + "/v1";
        var chat = client.PostAsJsonAsync("/api/settings/models/test", new ModelTestRequest("chat", "Online", endpoint, "slow-chat"), ct);
        try
        {
            await chatArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            using var embedding = await client.PostAsJsonAsync("/api/settings/models/test",
                new ModelTestRequest("embedding", "Online", endpoint, "embedding-test"), ct);
            embedding.EnsureSuccessStatusCode();
            var embedResult = await embedding.Content.ReadFromJsonAsync<ModelTestResultDto>(ct);
            Assert.True(embedResult!.Success);
            Assert.Equal("embedding", embedResult.Kind);
            Assert.False(chat.IsCompleted);
            Assert.Equal("Bearer " + AppHostFixture.EmbeddingApiKey, embeddingKey);
        }
        finally { finishChat.TrySetResult(); }
        using var chatResponse = await chat;
        chatResponse.EnsureSuccessStatusCode();
        var chatResult = await chatResponse.Content.ReadFromJsonAsync<ModelTestResultDto>(ct);
        Assert.True(chatResult!.Success);
        Assert.Equal("chat", chatResult.Kind);
        Assert.DoesNotContain("维度", chatResult.Message);
        Assert.Equal("Bearer " + AppHostFixture.ChatApiKey, chatKey);

        using var denied = await client.PostAsJsonAsync("/api/settings/models/test",
            new ModelTestRequest("chat", "Online", endpoint, "denied-chat"), ct);
        // 上游 401 是模型密钥失败，不能成为前端登录 401。
        Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
        var deniedResult = await denied.Content.ReadFromJsonAsync<ModelTestResultDto>(ct);
        Assert.Equal("authentication_failed", deniedResult!.Code);
        Assert.StartsWith("对话测试失败", deniedResult.Message);
        Assert.DoesNotContain("UPSTREAM-SHOULD-NOT-LEAK", deniedResult.Message);
        Assert.DoesNotContain("维度", deniedResult.Message);
        using var after = await client.GetFromJsonAsync<JsonDocument>("/api/settings", ct);
        Assert.Equal(before!.RootElement.GetProperty("llm").GetRawText(), after!.RootElement.GetProperty("llm").GetRawText());
    }
}
