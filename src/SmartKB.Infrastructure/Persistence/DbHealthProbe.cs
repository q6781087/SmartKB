using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.Infrastructure.Persistence;

/// <summary>
/// 数据库探活的 Npgsql 实现。健康检查只依赖 IDbHealthProbe，
/// 探测 SQL 与连接管理全部收敛在这里。
/// </summary>
public sealed class DbHealthProbe(SmartKbDbContext db) : IDbHealthProbe
{
    public bool IsRelational => db.Database.IsRelational();

    public Task<bool> CanConnectAsync(CancellationToken ct = default) =>
        db.Database.CanConnectAsync(ct);

    public async Task<VectorCapability> CheckVectorCapabilityAsync(CancellationToken ct = default)
    {
        const string sql = """
            SELECT
              EXISTS(SELECT 1 FROM pg_extension WHERE extname = 'vector') AS has_ext,
              EXISTS(SELECT 1 FROM pg_indexes WHERE tablename = 'kb_chunks'
                     AND indexdef ILIKE '%hnsw%') AS has_hnsw,
              EXISTS(SELECT 1 FROM pg_indexes
                     WHERE indexname = 'IX_kb_chunks_Content_Fts') AS has_fts
            """;

        var conn = db.Database.GetDbConnection();
        var closeAfter = conn.State != System.Data.ConnectionState.Open;
        if (closeAfter) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new VectorCapability(false, false, false);

            return new VectorCapability(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2));
        }
        finally
        {
            if (closeAfter) await conn.CloseAsync();
        }
    }
}
