using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Abstractions.Persistence;

/// <summary>调用级成本账本的持久化端口</summary>
public interface ICostStore : IStore
{
    void Add(AiCostEntry entry);

    /// <summary>时间窗口内的原始账本行（用于按天/按类别/按模型/按知识库在应用层聚合）</summary>
    Task<List<AiCostEntry>> ListSinceAsync(DateTime since, CancellationToken ct = default);

    /// <summary>
    /// 某时刻起已花金额合计（元）。kbId 非空时只算知识库范围包含该库的调用。
    /// 预算闸用：调用发出前查一次，超限直接拒绝，不烧 token。
    /// </summary>
    Task<decimal> SumCostAsync(DateTime since, long? kbId, CancellationToken ct = default);
}
