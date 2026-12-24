using System.Text.Json;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Configuration;

namespace SmartKB.Application.Services;

/// <summary>配置写入、模型测试、启动迁移共用同一份键白名单与动态值约束。</summary>
internal static class SettingValues
{
    private static readonly Dictionary<string, RagSettingDescriptor> Descriptors =
        RagDefaults.Descriptors.Concat(LlmDefaults.Descriptors)
            .ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);

    internal static RagSettingDescriptor Validate(string key, JsonElement value)
    {
        if (!Descriptors.TryGetValue(key, out var descriptor))
            throw new BusinessRuleException($"未知配置项：{key}");
        ValidateValue(descriptor, value);
        return descriptor;
    }

    internal static string Label(string key) => Descriptors[key].Label;

    private static void ValidateValue(RagSettingDescriptor d, JsonElement v)
    {
        // 数值项允许显式传 null = 清除该覆盖、恢复默认（前端"留空"）
        var isNull = v.ValueKind == JsonValueKind.Null;
        var ok = isNull
            ? d.Type is "int" or "number"
            : d.Type switch
            {
                "string" => v.ValueKind == JsonValueKind.String,
                "enum" => v.ValueKind == JsonValueKind.String,
                "bool" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "int" => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out _),
                "number" => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out _),
                _ => false
            };
        if (!ok)
            throw new BusinessRuleException($"配置项 {d.Label} 的值类型不正确（要求 {d.Type}）");
        if (isNull && d.Key == "llm.embedding.dims")
            throw new BusinessRuleException("向量维度固定为 1024");
        if (isNull) return;

        if (d.Key.StartsWith("llm."))
        {
            if (d.Key.EndsWith(".mode") && !LlmModes.IsValid(v.GetString()))
                throw new BusinessRuleException("模型模式仅支持 Local / Online");
            if (d.Key.EndsWith(".base_url") &&
                (!Uri.TryCreate(v.GetString(), UriKind.Absolute, out var uri) ||
                 uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
                 !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || v.GetString()!.Length > 500))
                throw new BusinessRuleException("模型端点必须是有效的 HTTP(S) 地址，不能包含账号、密码、查询参数或片段");
            if (d.Key.EndsWith(".model") && (string.IsNullOrWhiteSpace(v.GetString()) || v.GetString()!.Length > 200))
                throw new BusinessRuleException("模型名称长度须在 1–200 字符之间");
            if (d.Key.EndsWith(".dims") && v.GetInt32() != 1024)
                throw new BusinessRuleException("向量维度固定为 1024");
        }

        switch (d.Key)
        {
            case "rag.system_prompt" when v.GetString() is { Length: > 8000 } or { Length: 0 }:
                throw new BusinessRuleException("系统提示词长度须在 1–8000 字符之间");
            case "rag.rerank_provider" when v.GetString() is not ("Heuristic" or "Api"):
                throw new BusinessRuleException("重排实现仅支持 Heuristic 或 Api");
            case "rag.top_k" when v.GetInt32() is < 1 or > 30:
                throw new BusinessRuleException("top_k 须在 1–30 之间");
            case "rag.candidate_top_k" when v.GetInt32() is < 1 or > 100:
                throw new BusinessRuleException("candidate_top_k 须在 1–100 之间");
            case "rag.rerank_top_n" when v.GetInt32() is < 1 or > 50:
                throw new BusinessRuleException("rerank_top_n 须在 1–50 之间");
            case "rag.temperature" when v.GetDouble() is < 0 or > 2:
                throw new BusinessRuleException("temperature 须在 0–2 之间");
            case "rag.max_output_tokens" when v.GetInt32() is < 128 or > 32768:
                throw new BusinessRuleException("max_output_tokens 须在 128–32768 之间");
            case "rag.history_messages" when v.GetInt32() is < RagDefaults.HistoryMessagesMin or > RagDefaults.HistoryMessagesMax:
                throw new BusinessRuleException($"历史消息条数须在 {RagDefaults.HistoryMessagesMin}–{RagDefaults.HistoryMessagesMax} 之间");
            case "rag.tool_loop_max_iterations" when v.GetInt32() is < RagDefaults.ToolLoopMaxIterationsMin or > RagDefaults.ToolLoopMaxIterationsMax:
                throw new BusinessRuleException($"工具调用轮数上限须在 {RagDefaults.ToolLoopMaxIterationsMin}–{RagDefaults.ToolLoopMaxIterationsMax} 之间");
        }
    }
}
