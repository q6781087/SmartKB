using System.Text.Json;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Tools;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Features.AgentTools;

internal static class AgentToolMapping
{
    // 保存和试运行共用完整定义校验，不能靠请求校验替代执行前的安全检查。
    internal static AgentToolDefinition BuildDefinition(long id, AgentToolUpsertDto dto, string? allowedHosts)
    {
        if (ToolPolicy.ConflictsWithBuiltIn(dto.Name.Trim()))
            throw new BusinessRuleException($"{dto.Name.Trim()} 是内置工具名，请换一个");

        try
        {
            var def = new AgentToolDefinition(
                id,
                dto.Name.Trim(),
                dto.DisplayName.Trim(),
                (dto.Description ?? string.Empty).Trim(),
                dto.HttpMethod.Trim().ToUpperInvariant(),
                dto.UrlTemplate.Trim(),
                string.IsNullOrWhiteSpace(dto.BodyTemplate) ? null : dto.BodyTemplate.Trim(),
                AgentToolValidator.ParseParameters(dto.ParametersJson),
                NullIfBlank(dto.AuthHeaderName),
                NullIfBlank(dto.AuthEnvVar),
                dto.AuthValuePrefix,
                NullIfBlank(dto.AuthQueryParam),
                dto.TimeoutSeconds,
                dto.MaxResponseChars,
                ToolPolicy.ParseAllowedHosts(allowedHosts),
                dto.AllowedKbIds ?? [], dto.RequiresApproval);
            AgentToolValidator.Validate(def);
            return def;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            throw new BusinessRuleException(ex.Message);
        }
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    internal static void Apply(AgentToolUpsertDto dto, AgentTool entity)
    {
        entity.Name = dto.Name.Trim();
        entity.DisplayName = dto.DisplayName.Trim();
        entity.Description = (dto.Description ?? string.Empty).Trim();
        entity.HttpMethod = dto.HttpMethod.Trim().ToUpperInvariant();
        entity.UrlTemplate = dto.UrlTemplate.Trim();
        entity.BodyTemplate = NullIfBlank(dto.BodyTemplate);
        entity.ParametersJson = dto.ParametersJson;
        entity.AllowedKbIdsJson = JsonSerializer.Serialize(dto.AllowedKbIds ?? []);
        entity.AuthHeaderName = NullIfBlank(dto.AuthHeaderName);
        entity.AuthEnvVar = NullIfBlank(dto.AuthEnvVar);
        entity.AuthValuePrefix = NullIfBlank(dto.AuthValuePrefix);
        entity.AuthQueryParam = NullIfBlank(dto.AuthQueryParam);
        entity.TimeoutSeconds = dto.TimeoutSeconds;
        entity.MaxResponseChars = dto.MaxResponseChars;
        entity.Enabled = dto.Enabled;
        entity.RequiresApproval = dto.RequiresApproval;
        entity.SortOrder = dto.SortOrder;
        entity.UpdatedAt = DateTime.UtcNow;
    }

    internal static AgentToolUpsertDto ToUpsert(AgentTool t) => new(
        t.Name, t.DisplayName, t.Description, t.HttpMethod, t.UrlTemplate, t.BodyTemplate,
        t.ParametersJson, t.AuthHeaderName, t.AuthEnvVar, t.AuthValuePrefix, t.AuthQueryParam,
        t.TimeoutSeconds, t.MaxResponseChars, t.Enabled, t.SortOrder,
        AgentToolValidator.ParseAllowedKbIds(t.AllowedKbIdsJson).ToList(), t.RequiresApproval);

    internal static AgentToolDto ToDto(this AgentTool t, bool restricted) => new(
        t.Id, t.Name, t.DisplayName, t.Description, t.HttpMethod, t.UrlTemplate,
        t.BodyTemplate, t.ParametersJson, t.AuthHeaderName, t.AuthEnvVar, t.AuthValuePrefix, t.AuthQueryParam,
        t.TimeoutSeconds, t.MaxResponseChars, t.Enabled, t.SortOrder,
        !string.IsNullOrEmpty(t.AuthEnvVar) &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(t.AuthEnvVar)),
        restricted,
        AgentToolValidator.ParseAllowedKbIds(t.AllowedKbIdsJson).ToList(),
        t.CreatedAt, t.UpdatedAt, t.RequiresApproval,
        ToolPolicy.ConflictsWithBuiltIn(t.Name));
}
