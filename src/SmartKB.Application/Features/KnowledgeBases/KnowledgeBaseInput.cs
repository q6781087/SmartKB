using System.Text.Json;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Features.KnowledgeBases;

internal static class KnowledgeBaseInput
{
    private static readonly JsonSerializerOptions JsonOptions = new() { AllowTrailingCommas = true };

    // 更新命令必须先校验目标库的管理权限，再检查字段定义。
    internal static void Validate(SaveKnowledgeBaseRequest input)
    {
        // 与 PostgreSQL varchar(128) 一致，代理对表示的字符只计一次。
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.EnumerateRunes().Skip(128).Any())
            throw new BusinessRuleException("知识库名称须在 1–128 字之间");

        List<JsonElement> fields;
        try
        {
            fields = JsonSerializer.Deserialize<List<JsonElement>>(input.FieldSchemaJson ?? "", JsonOptions)
                ?? throw new BusinessRuleException("字段定义不是合法的 JSON 数组");
        }
        catch (JsonException)
        {
            throw new BusinessRuleException("字段定义不是合法的 JSON 数组");
        }

        var names = new HashSet<string>();
        foreach (var field in fields)
        {
            if (field.ValueKind != JsonValueKind.Object ||
                !field.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(name.GetString()) ||
                !field.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(label.GetString()))
                throw new BusinessRuleException("字段定义元素必须包含非空 name 与 label");

            if (field.TryGetProperty("type", out var type) &&
                (type.ValueKind != JsonValueKind.String || type.GetString() is not ("string" or "number" or "date")))
                throw new BusinessRuleException("字段 type 仅支持 string / number / date");

            if (!names.Add(name.GetString()!))
                throw new BusinessRuleException($"字段 name 重复：{name.GetString()}");
        }
    }

    internal static void Apply(this KnowledgeBase kb, SaveKnowledgeBaseRequest input)
    {
        kb.Name = input.Name;
        kb.Description = input.Description;
        kb.FieldSchemaJson = input.FieldSchemaJson;
        kb.EnableLedger = input.EnableLedger;
    }
}
