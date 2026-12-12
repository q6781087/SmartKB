using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Configuration;
using SmartKB.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Application.Services;

/// <summary>升级首次启动只导入缺失的非密钥项；不覆盖已有页面值，也不读取/写入 ApiKey。</summary>
public sealed class ModelConfigurationMigration(SmartKbDbContext db, LlmOptions baseline, IConfiguration config)
{
    private const string Marker = "system.model-configuration-migrated-v1";

    public async Task RunAsync(CancellationToken ct = default)
    {
        await using var modelLock = await EmbeddingModelLock.AcquireAsync(db, exclusive: true, ct);
        if (await db.Settings.AnyAsync(s => s.Key == Marker, ct)) return;
        var values = ModelConfiguration.Values(LlmDefaults.FromOptions(baseline));
        // AppHost 在移除旧参数资源后仍读取旧持久配置，只作为一次性升级输入。
        if (config["SmartKB:LegacyModelConfig"] is { Length: > 0 } legacy)
        {
            var imported = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(legacy)!;
            foreach (var (key, value) in imported)
                if (values.ContainsKey(key)) values[key] = value;
        }
        foreach (var (key, value) in values)
        {
            SettingsService.ValidateModelValue(key, value);
            if (!await db.Settings.AnyAsync(s => s.Key == key, ct))
                db.Settings.Add(new SysSetting { Key = key, ValueJson = value.GetRawText(), Description = "模型配置首次迁移" });
        }
        db.Settings.Add(new SysSetting { Key = Marker, ValueJson = "true", Description = "模型配置迁移完成" });
        await db.SaveChangesAsync(ct);
    }
}
