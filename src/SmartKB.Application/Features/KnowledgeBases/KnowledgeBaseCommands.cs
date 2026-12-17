using HandlerR.Abstractions;
using HandlerR.Contracts;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Application.Features.KnowledgeBases;

public sealed record CreateKnowledgeBaseCommand(SaveKnowledgeBaseRequest Input) : IRequest<KnowledgeBaseDto>;
public sealed record UpdateKnowledgeBaseCommand(long Id, SaveKnowledgeBaseRequest Input) : IRequest<KnowledgeBaseDto>;
public sealed record DeleteKnowledgeBaseCommand(long Id) : ICommand;

public sealed class CreateKnowledgeBaseHandler(IKnowledgeBaseStore kbs, ICurrentUser currentUser)
    : IRequestHandler<CreateKnowledgeBaseCommand, KnowledgeBaseDto>
{
    public async ValueTask<KnowledgeBaseDto> HandleAsync(CreateKnowledgeBaseCommand request, CancellationToken ct)
    {
        var input = request.Input;
        KnowledgeBaseInput.Validate(input);
        if (await kbs.AnyByNameAsync(input.Name, ct))
            throw new BusinessRuleException($"知识库 {input.Name} 已存在");

        // 通过 KbPermission.KbId 的外键关系传播新库 ID。两条 INSERT 由一次 SaveChanges 原子提交。
        // 即使创建者是管理员也保留直接授权，降级后仍可管理自己创建的库。
        var kb = new KnowledgeBase
        {
            Permissions = [new KbPermission { UserId = currentUser.UserId, Level = PermissionLevel.Manage }]
        };
        kb.Apply(input);
        kbs.Add(kb);
        await kbs.SaveChangesAsync(ct);
        return kb.ToDto(0);
    }
}

public sealed class UpdateKnowledgeBaseHandler(IKnowledgeBaseStore kbs, IKbAccessGuard guard)
    : IRequestHandler<UpdateKnowledgeBaseCommand, KnowledgeBaseDto>
{
    public async ValueTask<KnowledgeBaseDto> HandleAsync(UpdateKnowledgeBaseCommand request, CancellationToken ct)
    {
        var (id, input) = request;
        await using var tx = await kbs.BeginWriteAsync(id, ct);
        await guard.AssertManageAsync(id, ct);
        KnowledgeBaseInput.Validate(input);
        var kb = await kbs.FindAsync(id, ct) ?? throw new BusinessRuleException("知识库不存在");
        if (kb.Name != input.Name && await kbs.AnyByNameAsync(input.Name, ct))
            throw new BusinessRuleException($"知识库 {input.Name} 已存在");

        var count = await kbs.CountDocumentsAsync(id, ct);
        kb.Apply(input);
        await kbs.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return kb.ToDto(count);
    }
}

public sealed class DeleteKnowledgeBaseHandler(IKnowledgeBaseStore kbs, IKbAccessGuard guard)
    : IRequestHandler<DeleteKnowledgeBaseCommand, Unit>
{
    public async ValueTask<Unit> HandleAsync(DeleteKnowledgeBaseCommand request, CancellationToken ct)
    {
        guard.AssertAdmin();
        await using var tx = await kbs.BeginWriteAsync(request.Id, ct);
        var kb = await kbs.FindAsync(request.Id, ct) ?? throw new BusinessRuleException("知识库不存在");
        var count = await kbs.CountDocumentsAsync(kb.Id, ct);
        if (count > 0)
            throw new BusinessRuleException($"该库仍有 {count} 个文档，请先清空（避免向量孤儿数据）");

        kbs.Remove(kb);
        await kbs.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Unit.Value;
    }
}
