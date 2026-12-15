namespace SmartKB.Abstractions.Persistence;

/// <summary>向量能力探活结果：扩展、HNSW 向量索引、全文 GIN 索引是否就绪</summary>
public sealed record VectorCapability(bool HasVectorExtension, bool HasHnswIndex, bool HasFtsIndex);

/// <summary>
/// 数据库探活端口。交付层（健康检查）只关心"能不能连""向量能力齐不齐"，
/// 不持有 DbContext，也不关心具体提供程序或 SQL 方言。
/// </summary>
public interface IDbHealthProbe
{
    /// <summary>当前提供程序是否关系型；非关系型（单测）时向量能力检查应跳过</summary>
    bool IsRelational { get; }

    /// <summary>能否连接数据库</summary>
    Task<bool> CanConnectAsync(CancellationToken ct = default);

    /// <summary>检查 pgvector 扩展、HNSW 向量索引与全文 GIN 索引是否就绪</summary>
    Task<VectorCapability> CheckVectorCapabilityAsync(CancellationToken ct = default);
}
