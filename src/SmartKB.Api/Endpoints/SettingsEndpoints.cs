using System.ClientModel;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using SmartKB.Abstractions.Configuration;
using SmartKB.AI.Chat;
using SmartKB.AI.Embedding;
using SmartKB.Api.Audit;
using SmartKB.Api.Problems;
using SmartKB.Application;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 运行时配置中心（仅管理员）：系统提示词、检索/重排/生成参数。
/// 保存后立即对新问答生效，无需重启、无需改代码重新发版。
/// 连接串与 ApiKey 不在此处——只允许环境变量注入。
///
/// 对应迁移前的 <c>SettingsController</c>：
///   GET  /api/settings                 配置项列表
///   PUT  /api/settings                 批量保存
///   POST /api/settings/reset           恢复默认
///   POST /api/settings/models/rebuild  排队重建嵌入
///   POST /api/settings/models/cancel   放弃待应用配置
///   POST /api/settings/models/test     模型连通性测试
///
/// 采用实例类（而非静态类）是因为 <c>Test</c> 独占 200 行并以 4 个依赖做本地闭包；
/// 依赖只在构造注入一次，比在 handler 签名里堆参数更好读。
/// </summary>
public sealed class SettingsEndpoints(
    ISettingsService settings,
    EmbeddingRebuildService rebuild,
    IHttpClientFactory clients,
    LlmOptions baseline)
{
    /// <summary>配置项列表（含默认值、当前生效值、来源）</summary>
    public async Task<IResult> GetAll(ClaimsPrincipal user, CancellationToken ct)
        => !user.IsAdmin()
            ? ProblemResponse.Forbidden()
            : Results.Ok(await settings.GetAllAsync(ct));

    /// <summary>批量保存；key 白名单 + 类型/范围校验在 SettingsService 内强制</summary>
    public async Task<IResult> Update(
        [FromBody] Dictionary<string, JsonElement> updates, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!user.IsAdmin()) return ProblemResponse.Forbidden();
        var effective = await settings.UpdateAsync(updates, ct);
        return Results.Ok(new { effective, message = "配置已保存；嵌入模型如需重建，请在模型页执行重建并应用" });
    }

    /// <summary>恢复默认（删除所有 rag.* 覆盖记录）</summary>
    public async Task<IResult> Reset(ClaimsPrincipal user, CancellationToken ct)
        => !user.IsAdmin()
            ? ProblemResponse.Forbidden()
            : Results.Ok(await settings.ResetAsync(ct));

    public async Task<IResult> Rebuild(ClaimsPrincipal user, CancellationToken ct)
    {
        if (!user.IsAdmin()) return ProblemResponse.Forbidden();
        await rebuild.QueueAsync(ct);
        return Results.Json(
            new { message = "重建已排队；完成前继续使用原嵌入模型" },
            statusCode: StatusCodes.Status202Accepted);
    }

    public async Task<IResult> Cancel(ClaimsPrincipal user, CancellationToken ct)
    {
        if (!user.IsAdmin()) return ProblemResponse.Forbidden();
        await rebuild.CancelAsync(ct);
        return Results.Ok(new { message = "已放弃待应用的嵌入配置" });
    }

    public async Task<IResult> Test(
        [FromBody] ModelTestRequest request, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!user.IsAdmin()) return ProblemResponse.Forbidden();
        if (request.Kind is not ("chat" or "embedding"))
            return Results.BadRequest(new { message = "模型类型须为 chat 或 embedding" });
        var label = request.Kind == "chat" ? "对话" : "嵌入";
        var watch = Stopwatch.StartNew();
        IResult Failure(string code, string detail, bool invalid = false)
        {
            var result = new ModelTestResultDto(request.Kind, false, code, $"{label}测试失败：{detail}", watch.ElapsedMilliseconds);
            return invalid ? Results.BadRequest(result) : Results.Ok(result);
        }
        IResult HttpFailure(int status) => status switch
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
            return Results.Ok(new ModelTestResultDto(request.Kind, true, "ok", request.Kind == "embedding"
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

/// <summary>设置端点路由注册；实体 <see cref="SettingsEndpoints"/> 从 DI 解析（Scoped）</summary>
public static class SettingsEndpointExtensions
{
    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapGet("", (SettingsEndpoints e, ClaimsPrincipal user, CancellationToken ct) => e.GetAll(user, ct));
        group.MapPut("", (SettingsEndpoints e, [FromBody] Dictionary<string, JsonElement> updates, ClaimsPrincipal user, CancellationToken ct) => e.Update(updates, user, ct));
        group.MapPost("/reset", (SettingsEndpoints e, ClaimsPrincipal user, CancellationToken ct) => e.Reset(user, ct));
        group.MapPost("/models/rebuild", (SettingsEndpoints e, ClaimsPrincipal user, CancellationToken ct) => e.Rebuild(user, ct));
        group.MapPost("/models/cancel", (SettingsEndpoints e, ClaimsPrincipal user, CancellationToken ct) => e.Cancel(user, ct));
        group.MapPost("/models/test", (SettingsEndpoints e, [FromBody] ModelTestRequest request, ClaimsPrincipal user, CancellationToken ct) => e.Test(request, user, ct));

        return app;
    }
}
