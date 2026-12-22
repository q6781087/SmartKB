using Microsoft.EntityFrameworkCore;
using Pgvector;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Tests.Persistence;

/// <summary>
/// 向量列的持久化映射回归：实体层用 float[]，列上是 pgvector 的 vector(1024)。
/// 只需构建 Npgsql 模型即可断言，不连接数据库——因此能在无 PG 环境的 CI 里跑。
/// </summary>
public class VectorColumnMappingTests
{
    private static SmartKbDbContext NpgsqlModel() =>
        new(new DbContextOptionsBuilder<SmartKbDbContext>()
            .UseNpgsql(
                "Host=localhost;Port=5432;Database=smartkb;Username=smartkb;Password=smartkb",
                npgsql => npgsql.UseVector())
            .Options);

    // 分块向量列，映射为 vector1024，并经 float 数组往返。
    [Fact]
    public void ChunkEmbedding_RoundTripsFloatArraysAsVector1024()
    {
        using var db = NpgsqlModel();
        var property = db.Model.FindEntityType(typeof(KbChunk))!
            .FindProperty(nameof(KbChunk.Embedding))!;

        Assert.Equal("vector(1024)", property.GetColumnType());
        Assert.Equal(typeof(float[]), property.ClrType);

        var converter = property.GetValueConverter();
        Assert.NotNull(converter);

        var embedding = Enumerable.Range(0, 1024).Select(i => i / 1024f).ToArray();
        var provider = Assert.IsType<Vector>(converter.ConvertToProvider(embedding));
        Assert.Equal(1024, provider.ToArray().Length);

        var roundTrip = Assert.IsType<float[]>(converter.ConvertFromProvider(provider));
        Assert.Equal(embedding, roundTrip);
    }

    // 分块向量列，保留 HNSW 余弦索引。
    [Fact]
    public void ChunkEmbedding_PreservesHnswCosineIndex()
    {
        using var db = NpgsqlModel();
        var ddl = db.Database.GenerateCreateScript();

        // 迁移脚本才是最终事实：列类型必须是 vector(1024)，索引必须是 hnsw + 余弦运算类，
        // 否则 RAG 向量路会退化成全表顺序扫描。
        Assert.Contains("\"Embedding\" vector(1024)", ddl, StringComparison.Ordinal);
        Assert.Contains("USING hnsw", ddl, StringComparison.Ordinal);
        Assert.Contains("vector_cosine_ops", ddl, StringComparison.Ordinal);
    }

    // 暂存向量列，同样映射为 vector1024。
    [Fact]
    public void StagedEmbedding_MapsToVector1024()
    {
        using var db = NpgsqlModel();
        var property = db.Model.FindEntityType(typeof(EmbeddingRebuildVector))!
            .FindProperty(nameof(EmbeddingRebuildVector.Embedding))!;

        Assert.Equal("vector(1024)", property.GetColumnType());
        Assert.NotNull(property.GetValueConverter());
    }

    // 空向量在数据库中按 null 存取。
    [Fact]
    public void EmptyVector_UsesNullStorage()
    {
        using var db = NpgsqlModel();
        var converter = db.Model.FindEntityType(typeof(KbChunk))!
            .FindProperty(nameof(KbChunk.Embedding))!.GetValueConverter()!;

        Assert.Null(converter.ConvertToProvider(null));
        Assert.Null(converter.ConvertFromProvider(null));
    }
}
