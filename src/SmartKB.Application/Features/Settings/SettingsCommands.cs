using System.Text.Json;
using FluentValidation;
using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Application.Features.Settings;

public sealed record UpdateSettingsCommand(IReadOnlyDictionary<string, JsonElement> Updates) : IRequest<RagSettings>;
public sealed record ResetSettingsCommand : IRequest<RagSettings>;

public sealed class UpdateSettingsValidator : AbstractValidator<UpdateSettingsCommand>
{
    public UpdateSettingsValidator()
    {
        RuleFor(x => x.Updates).Cascade(CascadeMode.Stop)
            .NotNull().WithMessage("没有需要更新的配置项")
            .Must(values => values.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == values.Count)
            .WithMessage("配置项不能重复（键名不区分大小写）");
    }
}

/// <summary>保存和恢复默认都可能产生待重建配置，二者共用模型锁、暂存规则和提交边界。</summary>
public sealed class SettingsCommandHandler(ISettingsStore settings, IEmbeddingRebuildStore rebuild,
    SettingsService runtime, SettingsCache cache, ICurrentUser user)
    : IRequestHandler<UpdateSettingsCommand, RagSettings>, IRequestHandler<ResetSettingsCommand, RagSettings>
{
    public async ValueTask<RagSettings> HandleAsync(UpdateSettingsCommand request, CancellationToken ct)
    {
        user.AssertSettingsAdmin();
        // 空对象沿用旧接口的业务错误信封，保持 title、detail 和 message 不变。
        if (request.Updates.Count == 0)
            throw new BusinessRuleException("没有需要更新的配置项");
        // 整批校验并规范化键名后才加锁。暂存逻辑只修改本地副本。
        var updates = new Dictionary<string, JsonElement>();
        foreach (var (key, value) in request.Updates)
            updates.Add(SettingValues.Validate(key, value).Key, value);

        await using var gate = await settings.AcquireModelLockAsync(exclusive: true, ct);
        var staged = await StageEmbeddingAsync(updates, ct);
        foreach (var (key, value) in updates)
        {
            if (staged && key.StartsWith("llm.embedding.")) continue;
            var row = await settings.GetOrCreateAsync(key, ct);
            row.Description ??= SettingValues.Label(key);
            row.ValueJson = JsonSerializer.Serialize(value);
            row.UpdatedAt = DateTime.UtcNow;
        }
        return await SaveAsync(ct);
    }

    public async ValueTask<RagSettings> HandleAsync(ResetSettingsCommand request, CancellationToken ct)
    {
        user.AssertSettingsAdmin();
        await using var gate = await settings.AcquireModelLockAsync(exclusive: true, ct);
        var staged = await StageEmbeddingAsync(ModelConfiguration.EmbeddingValues(runtime.BuildLlmDefaults()), ct);
        var rows = await settings.ListRuntimeSettingsForWriteAsync(ct);
        if (staged) rows = rows.Where(s => !s.Key.StartsWith("llm.embedding.")).ToList();
        if (rows.Count > 0) settings.RemoveRange(rows);
        return await SaveAsync(ct);
    }

    private async Task<RagSettings> SaveAsync(CancellationToken ct)
    {
        // 两个 Store 共享 Scoped DbContext，配置行与任务变更一次提交。
        await settings.SaveChangesAsync(ct);
        cache.Invalidate();
        return await runtime.GetAsync(ct);
    }

    private async Task<bool> StageEmbeddingAsync(Dictionary<string, JsonElement> updates, CancellationToken ct)
    {
        if (!updates.Keys.Any(k => k.StartsWith("llm.embedding."))) return false;
        var current = await runtime.GetLlmAsync(ct);
        var latest = await rebuild.GetLatestJobAsync(ct);
        if (latest is { Status: "queued" or "running" })
            throw new BusinessRuleException("嵌入模型正在重建，请等待任务完成后再修改或恢复默认值");
        var basis = latest is { Status: "pending" or "failed" }
            ? LlmDefaults.Apply(current, ModelConfiguration.ReadPending(latest)) : current;
        var proposed = LlmDefaults.Apply(basis, updates);
        if (latest is { Status: "pending" or "failed" })
        {
            latest.Status = "cancelled";
            latest.Error = null;
            latest.UpdatedAt = DateTime.UtcNow;
        }
        if (ModelConfiguration.SameEmbedding(current, proposed)) return false;
        if (!await rebuild.HasChunksAsync(ct))
        {
            foreach (var (key, value) in ModelConfiguration.EmbeddingValues(proposed)) updates[key] = value;
            return false;
        }
        rebuild.AddJob(new EmbeddingRebuildJob
        {
            ConfigurationJson = JsonSerializer.Serialize(ModelConfiguration.EmbeddingValues(proposed)),
            Total = await rebuild.CountChunksAsync(ct)
        });
        return true;
    }
}
