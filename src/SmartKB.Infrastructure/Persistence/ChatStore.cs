using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>会话与消息的 EF Core 实现</summary>
public sealed class ChatStore(SmartKbDbContext db) : StoreBase(db), IChatStore
{
    public Task<ChatSession?> FindOwnedSessionAsync(
        long userId, long sessionId, CancellationToken ct = default) =>
        Db.ChatSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);

    public Task<List<ChatSession>> ListSessionsAsync(long userId, CancellationToken ct = default) =>
        Db.ChatSessions.AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.LastActiveAt)
            .ToListAsync(ct);

    public Task<List<ChatMessage>> ListMessagesAsync(long sessionId, CancellationToken ct = default) =>
        Db.ChatMessages.AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .OrderBy(m => m.Id)
            .ToListAsync(ct);

    public Task<List<ChatMessage>> ListRecentMessagesAsync(
        long sessionId, int take, CancellationToken ct = default) =>
        Db.ChatMessages.AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .OrderByDescending(m => m.Id)
            .Take(take)
            .ToListAsync(ct);

    public void AddSession(ChatSession session) => Db.ChatSessions.Add(session);

    public void RemoveSession(ChatSession session) => Db.ChatSessions.Remove(session);

    public void AddMessage(ChatMessage message) => Db.ChatMessages.Add(message);
}

/// <summary>运行时配置的 EF Core 实现</summary>
public sealed class SettingsStore(SmartKbDbContext db) : StoreBase(db), ISettingsStore
{
    private const string KeyPrefix = "rag.";
    private const string LlmKeyPrefix = "llm.";

    public Task<List<SysSetting>> ListRuntimeSettingsAsync(CancellationToken ct = default) =>
        Db.Settings.AsNoTracking()
            .Where(s => s.Key.StartsWith(KeyPrefix) || s.Key.StartsWith(LlmKeyPrefix))
            .ToListAsync(ct);

    public Task<List<SysSetting>> ListRuntimeSettingsForWriteAsync(CancellationToken ct = default) =>
        Db.Settings
            .Where(s => s.Key.StartsWith(KeyPrefix) || s.Key.StartsWith(LlmKeyPrefix))
            .ToListAsync(ct);

    public async Task<SysSetting?> FindAsync(string key, CancellationToken ct = default) =>
        await Db.Settings.FindAsync([key], ct);

    public Task<bool> AnyAsync(string key, CancellationToken ct = default) =>
        Db.Settings.AnyAsync(s => s.Key == key, ct);

    public async Task<SysSetting> GetOrCreateAsync(string key, CancellationToken ct = default)
    {
        var row = await Db.Settings.FindAsync([key], ct);
        if (row is not null) return row;
        row = new SysSetting { Key = key };
        Db.Settings.Add(row);
        return row;
    }

    public void Add(SysSetting setting) => Db.Settings.Add(setting);

    public void RemoveRange(IEnumerable<SysSetting> settings) => Db.Settings.RemoveRange(settings);
}

/// <summary>配置化 Agent 工具的 EF Core 实现</summary>
public sealed class AgentToolStore(SmartKbDbContext db) : StoreBase(db), IAgentToolStore
{
    public Task<List<AgentTool>> ListAsync(CancellationToken ct = default) =>
        Db.AgentTools.AsNoTracking()
            .OrderBy(t => t.SortOrder).ThenBy(t => t.Id)
            .ToListAsync(ct);

    public Task<List<AgentTool>> ListEnabledAsync(int max, CancellationToken ct = default) =>
        Db.AgentTools.AsNoTracking()
            .Where(t => t.Enabled)
            .OrderBy(t => t.SortOrder).ThenBy(t => t.Id)
            .Take(max)
            .ToListAsync(ct);

    public Task<List<AgentToolGrant>> ListAllGrantsAsync(CancellationToken ct = default) =>
        Db.AgentToolGrants.AsNoTracking().ToListAsync(ct);

    public async Task<List<long>> ListRestrictedToolIdsAsync(CancellationToken ct = default) =>
        await Db.AgentToolGrants.AsNoTracking()
            .Select(g => g.ToolId).Distinct().ToListAsync(ct);

    public Task<AgentTool?> FindAsync(long id, CancellationToken ct = default) =>
        Db.AgentTools.FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<bool> AnyByNameAsync(string name, long? excludeId, CancellationToken ct = default) =>
        Db.AgentTools.AsNoTracking()
            .AnyAsync(t => t.Name == name && (excludeId == null || t.Id != excludeId), ct);

    public async Task<ITransactionScope?> BeginQuotaWriteAsync(CancellationToken ct = default)
    {
        var tx = await BeginTransactionAsync(ct);
        if (tx is null) return null;
        try
        {
            // 所有工具共享同一配额。计数必须在取得锁后的独立语句中执行，才能看到前一个事务的提交。
            await Db.Database.ExecuteSqlRawAsync("""
                SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
                SELECT pg_advisory_xact_lock(hashtextextended('SmartKB.AgentTools.EnabledQuota', 0));
                """, ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    public Task<int> CountEnabledAsync(long? excludeId, CancellationToken ct = default) =>
        Db.AgentTools.AsNoTracking()
            .CountAsync(t => t.Enabled && (excludeId == null || t.Id != excludeId), ct);

    public Task<bool> AnyGrantAsync(long toolId, CancellationToken ct = default) =>
        Db.AgentToolGrants.AsNoTracking().AnyAsync(g => g.ToolId == toolId, ct);

    public Task<List<AgentToolGrant>> ListGrantsAsync(
        long toolId, bool tracking = false, CancellationToken ct = default)
    {
        var query = tracking ? Db.AgentToolGrants : Db.AgentToolGrants.AsNoTracking();
        return query.Where(g => g.ToolId == toolId).ToListAsync(ct);
    }

    public void Add(AgentTool tool) => Db.AgentTools.Add(tool);

    public void Remove(AgentTool tool) => Db.AgentTools.Remove(tool);

    public void AddGrants(IEnumerable<AgentToolGrant> grants) => Db.AgentToolGrants.AddRange(grants);

    public void RemoveGrants(IEnumerable<AgentToolGrant> grants) => Db.AgentToolGrants.RemoveRange(grants);
}
