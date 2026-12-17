using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;

namespace SmartKB.Application.Features.Settings;

public sealed record QueueEmbeddingRebuildCommand : ICommand;
public sealed record CancelEmbeddingRebuildCommand : ICommand;

public sealed class EmbeddingRebuildCommandHandler(IEmbeddingRebuildStore rebuild, ICurrentUser user)
    : IRequestHandler<QueueEmbeddingRebuildCommand, Unit>, IRequestHandler<CancelEmbeddingRebuildCommand, Unit>
{
    public ValueTask<Unit> HandleAsync(QueueEmbeddingRebuildCommand request, CancellationToken ct) =>
        TransitionAsync("queued", "没有待应用的嵌入模型配置，或任务已经在运行", ct);

    public ValueTask<Unit> HandleAsync(CancelEmbeddingRebuildCommand request, CancellationToken ct) =>
        TransitionAsync("cancelled", "只能放弃尚未开始或已失败的重建任务", ct);

    private async ValueTask<Unit> TransitionAsync(string status, string error, CancellationToken ct)
    {
        user.AssertSettingsAdmin();
        await using var gate = await rebuild.AcquireModelLockAsync(exclusive: true, ct);
        var job = await rebuild.GetLatestJobAsync(ct);
        if (job is not { Status: "pending" or "failed" })
            throw new BusinessRuleException(error);

        job.Status = status;
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        await rebuild.SaveChangesAsync(ct);
        return Unit.Value;
    }
}
