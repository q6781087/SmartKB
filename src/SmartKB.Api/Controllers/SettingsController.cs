using System.Text.Json;
using System.ClientModel;
using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Application.Services;
using SmartKB.Application;
using SmartKB.Application.Dtos;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Chat;
using SmartKB.AI.Embedding;
using Microsoft.Extensions.AI;

namespace SmartKB.Api.Controllers;

/// <summary>
/// 运行时配置中心（仅管理员）：系统提示词、检索/重排/生成参数。
/// 保存后立即对新问答生效，无需重启、无需改代码重新发版。
/// 连接串与 ApiKey 不在此处——只允许环境变量注入。
/// </summary>
[ApiController]
[Authorize]
[Route("api/settings")]
public class SettingsController(ISettingsService settings, EmbeddingRebuildService rebuild,
    IHttpClientFactory clients, LlmOptions baseline) : ControllerBase
{
    private bool IsNotAdmin => !User.IsAdmin();

    /// <summary>配置项列表（含默认值、当前生效值、来源）</summary>
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
        => IsNotAdmin ? Forbid() : Ok(await settings.GetAllAsync(ct));

    /// <summary>批量保存；key 白名单 + 类型/范围校验在 SettingsService 内强制</summary>
    [HttpPut]
    public async Task<IActionResult> Update(
        [FromBody] Dictionary<string, JsonElement> updates, CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        var effective = await settings.UpdateAsync(updates, ct);
        return Ok(new { effective, message = "配置已保存；嵌入模型如需重建，请在模型页执行重建并应用" });
    }

    /// <summary>恢复默认（删除所有 rag.* 覆盖记录）</summary>
    [HttpPost("reset")]
    public async Task<IActionResult> Reset(CancellationToken ct)
        => IsNotAdmin ? Forbid() : Ok(await settings.ResetAsync(ct));

    [HttpPost("models/rebuild")]
    public async Task<IActionResult> Rebuild(CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        await rebuild.QueueAsync(ct);
        return Accepted(new { message = "重建已排队；完成前继续使用原嵌入模型" });
    }

    [HttpPost("models/cancel")]
    public async Task<IActionResult> Cancel(CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        await rebuild.CancelAsync(ct);
        return Ok(new { message = "已放弃待应用的嵌入配置" });
    }

    [HttpPost("models/test")]
    public async Task<IActionResult> Test(ModelTestRequest request, CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        if (request.Kind is not ("chat" or "embedding"))
            return BadRequest(new { message = "模型类型须为 chat 或 embedding" });
        var label = request.Kind == "chat" ? "对话" : "嵌入";
        var watch = Stopwatch.StartNew();
        IActionResult Failure(string code, string detail, bool invalid = false)
        {
            var result = new ModelTestResultDto(request.Kind, false, code, $"{label}测试失败：{detail}", watch.ElapsedMilliseconds);
            return invalid ? BadRequest(result) : Ok(result);
        }
        IActionResult HttpFailure(int status) => status switch
        {
            401 or 403 => Failure("authentication_failed", $"{label}服务拒绝了 API Key（HTTP {status}），请检查该服务的密钥与权限。"),
            404 => Failure("not_found", $"未找到{label}接口或模型（HTTP 404），请检查服务地址和模型名称。"),
            429 => Failure("rate_limited", $"{label}服务限流或配额不足（HTTP 429），请稍后重试。"),
            400 or 422 => Failure("request_rejected", request.Kind == "embedding"
                ? $"嵌入服务拒绝请求（HTTP {status}），请检查模型名称、接口兼容性及是否支持 1024 维输出。"
                : $"对话服务拒绝请求（HTTP {status}），请检查模型名称和对话接口兼容性。"),
            >= 500 => Failure("service_unavailable", $"{label}服务暂不可用（HTTP {status}），请稍后重试。"),
            > 0 => Failure("http_error", $"{label}服务返回 HTTP {status}，请检查该服务配置。"),
            _ => Failure("connection_failed", $"无法连接{label}服务，请检查服务地址、网络及证书。")
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var prefix = $"llm.{request.Kind}.";
            var values = new Dictionary<string, JsonElement>
            {
                [prefix + "mode"] = JsonSerializer.SerializeToElement(request.Mode),
                [prefix + "base_url"] = JsonSerializer.SerializeToElement(request.BaseUrl),
                [prefix + "model"] = JsonSerializer.SerializeToElement(request.Model)
            };
            if (request.Kind == "embedding") values[prefix + "dims"] = JsonSerializer.SerializeToElement(request.Dimensions);
            foreach (var (key, value) in values) SettingsService.ValidateModelValue(key, value);
            var options = LlmDefaults.Merge(baseline, LlmDefaults.Apply(LlmDefaults.FromOptions(baseline), values));
            var apiKey = request.Kind == "chat" ? options.Chat.ApiKey : options.Embedding.ApiKey;
            if (!LlmModes.IsLocal(request.Mode) && string.IsNullOrWhiteSpace(apiKey))
                return Failure("missing_api_key", $"在线模式尚未配置{label}服务 API Key，请在 Aspire 或部署环境中配置对应密钥。");
            if (request.Kind == "embedding")
            {
                var provider = new OpenAiEmbeddingProvider(clients, options);
                await provider.EmbedBatchAsync(["SmartKB 模型连接测试"], timeout.Token);
            }
            else
            {
                using var client = ChatClientFactory.Create(options);
                var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Reply OK")],
                    new ChatOptions { MaxOutputTokens = 8 }, timeout.Token);
                if (string.IsNullOrWhiteSpace(response.Text))
                    return Failure("invalid_response", "对话服务返回了空回答，请检查模型和接口兼容性。");
            }
            return Ok(new ModelTestResultDto(request.Kind, true, "ok", request.Kind == "embedding"
                ? "嵌入测试成功，返回 1024 维有效向量。" : "对话测试成功，已收到模型回答。", watch.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failure("timeout", $"{label}请求超时（最长 20 秒），请检查服务响应速度后重试。"); }
        catch (BusinessRuleException ex) { return Failure("invalid_configuration", ex.Message, invalid: true); }
        catch (EmbeddingResponseException ex)
        {
            return Failure(ex.Code, ex.Code == "dimension_mismatch"
                ? "嵌入服务返回的向量维度不符，当前要求 1024 维；请检查模型及维度设置。"
                : "嵌入响应缺少有效向量、数量不符或索引异常，请检查 OpenAI 兼容接口。");
        }
        catch (ClientResultException ex) { return HttpFailure(ex.Status); }
        catch (HttpRequestException ex) { return HttpFailure((int?)ex.StatusCode ?? 0); }
        catch (JsonException) { return Failure("invalid_response", $"{label}服务返回的内容不是有效的模型响应，请检查接口兼容性。"); }
        catch (Exception)
        {
            return Failure("test_failed", $"{label}测试未完成，请检查该模型服务的接口兼容性后重试。");
        }
    }
}
