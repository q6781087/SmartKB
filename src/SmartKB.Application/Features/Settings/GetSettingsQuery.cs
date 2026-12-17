using System.Text.Json;
using HandlerR.Abstractions;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;

namespace SmartKB.Application.Features.Settings;

public sealed record GetSettingsQuery : IQuery<SettingsResponse>;

public sealed class GetSettingsHandler(ISettingsStore settings, IEmbeddingRebuildStore rebuild,
    SettingsService runtime, LlmOptions baseline, ICurrentUser user)
    : IRequestHandler<GetSettingsQuery, SettingsResponse>
{
    public async ValueTask<SettingsResponse> HandleAsync(GetSettingsQuery request, CancellationToken ct)
    {
        user.AssertSettingsAdmin();
        // 阻止保存或激活模型穿插在两次读取之间，避免把旧任务和新配置拼到一起。
        await using var gate = await settings.AcquireModelLockAsync(exclusive: false, ct);
        var job = await rebuild.GetLatestJobAsync(ct);
        var pending = job is { Status: "pending" or "queued" or "running" or "failed" }
            ? ModelConfiguration.ReadPending(job) : new Dictionary<string, JsonElement>();
        var runtimeRows = await settings.ListRuntimeSettingsAsync(ct);
        var overrides = SettingsService.ToOverrides(runtimeRows);
        var defaults = runtime.BuildDefaults();
        var effective = SettingsService.Apply(defaults, overrides);
        var llmDefaults = runtime.BuildLlmDefaults();
        var llmEffective = LlmDefaults.Apply(llmDefaults, overrides);

        var rows = runtimeRows.ToDictionary(s => s.Key, StringComparer.Ordinal);

        var items = RagDefaults.Descriptors.Concat(LlmDefaults.Descriptors).Select(d =>
        {
            var hasOverride = overrides.TryGetValue(d.Key, out var value);
            if (!hasOverride)
                value = SettingsService.DefaultValue(d.Key, defaults, llmEffective);
            var isPending = pending.TryGetValue(d.Key, out var pendingValue);
            if (isPending) value = pendingValue;
            return new SettingItemDto(
                d.Key, d.Label, d.Group, d.Type, d.Description,
                value, isPending ? "pending" : hasOverride ? "database" : "default",
                hasOverride && rows.TryGetValue(d.Key, out var row) ? row.UpdatedAt : null);
        }).ToList();

        return new SettingsResponse(items, effective, llmEffective,
            job is null ? null : new EmbeddingRebuildDto(job.Id, job.Status, job.Completed, job.Total, job.Error),
            !string.IsNullOrWhiteSpace(baseline.Chat.ApiKey), !string.IsNullOrWhiteSpace(baseline.Embedding.ApiKey));
    }
}

internal static class SettingsAuthorization
{
    internal static void AssertSettingsAdmin(this ICurrentUser user)
    {
        if (!user.IsAdmin) throw new ForbiddenException("仅管理员可执行此操作");
    }
}
