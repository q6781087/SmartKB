using System.Diagnostics;
using System.Text.Json;
using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Abstractions.Configuration;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Application.Features.Settings;

public sealed record TestModelConnectionCommand(ModelTestRequest Input) : IRequest<ModelTestResultDto>;

public sealed class TestModelConnectionHandler(IModelConnectionTester tester, LlmOptions baseline, ICurrentUser user)
    : IRequestHandler<TestModelConnectionCommand, ModelTestResultDto>
{
    public async ValueTask<ModelTestResultDto> HandleAsync(TestModelConnectionCommand command, CancellationToken ct)
    {
        user.AssertSettingsAdmin();
        ct.ThrowIfCancellationRequested();
        var request = command.Input;
        if (request.Kind is not ("chat" or "embedding"))
            return new(request.Kind, false, "invalid_kind", "模型类型须为 chat 或 embedding", 0);

        var label = request.Kind == "chat" ? "对话" : "嵌入";
        var watch = Stopwatch.StartNew();
        ModelTestResultDto Failure(string code, string detail) =>
            new(request.Kind, false, code, $"{label}测试失败：{detail}", watch.ElapsedMilliseconds);

        ModelTestResultDto HttpFailure(int status) => status switch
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
            foreach (var (key, value) in values) SettingValues.Validate(key, value);
            var options = LlmDefaults.Merge(baseline, LlmDefaults.Apply(LlmDefaults.FromOptions(baseline), values));
            var apiKey = request.Kind == "chat" ? options.Chat.ApiKey : options.Embedding.ApiKey;
            if (!LlmModes.IsLocal(request.Mode) && string.IsNullOrWhiteSpace(apiKey))
                return Failure("missing_api_key", $"在线模式尚未配置{label}服务 API Key，请在 Aspire 或部署环境中配置对应密钥。");

            var outcome = await tester.TestAsync(request.Kind, options, timeout.Token);
            return outcome switch
            {
                ModelProbeOutcome.EmptyChat => Failure("invalid_response", "对话服务返回了空回答，请检查模型和接口兼容性。"),
                ModelProbeOutcome.DimensionMismatch => Failure("dimension_mismatch", "嵌入服务返回的向量维度不符，当前要求 1024 维；请检查模型及维度设置。"),
                ModelProbeOutcome.InvalidEmbedding => Failure("invalid_response", "嵌入响应缺少有效向量、数量不符或索引异常，请检查 OpenAI 兼容接口。"),
                ModelProbeOutcome.Success => new(request.Kind, true, "ok", request.Kind == "embedding"
                    ? "嵌入测试成功，返回 1024 维有效向量。" : "对话测试成功，已收到模型回答。", watch.ElapsedMilliseconds),
                _ => Failure("test_failed", "模型测试未完成")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failure("timeout", $"{label}请求超时（最长 20 秒），请检查服务响应速度后重试。"); }
        catch (BusinessRuleException ex) { return Failure("invalid_configuration", ex.Message); }
        catch (HttpRequestException ex) { return HttpFailure((int?)ex.StatusCode ?? 0); }
        catch (JsonException) { return Failure("invalid_response", $"{label}服务返回的内容不是有效的模型响应，请检查接口兼容性。"); }
        catch (Exception)
        {
            return Failure("test_failed", $"{label}测试未完成，请检查该模型服务的接口兼容性后重试。");
        }
    }
}
