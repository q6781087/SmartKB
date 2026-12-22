using HandlerR.Abstractions;
using HandlerR.Contracts;
using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Ingestion;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Application.Features.Documents;

/// <summary>输入流由调用方持有，须在 SendAsync 完成后释放。</summary>
/// <param name="Replace">同名替换：旧版本先下线，新文档入库成功后自动删除，失败自动恢复。</param>
public sealed record UploadDocumentCommand(long KbId, Stream Content, string FileName, string? MetadataJson, bool Replace = false)
    : IRequest<DocumentDto>;

public sealed class UploadDocumentHandler(
    IDocumentStore documents, IKnowledgeBaseStore kbs, IDocumentQueue queue,
    IConfiguration configuration, IKbAccessGuard guard, ICurrentUser currentUser)
    : IRequestHandler<UploadDocumentCommand, DocumentDto>
{
    private static readonly Dictionary<string, DocumentType> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = DocumentType.Docx,
        [".pdf"] = DocumentType.Pdf,
        [".xlsx"] = DocumentType.Xlsx,
        [".txt"] = DocumentType.Txt,
        [".md"] = DocumentType.Md
    };

    public async ValueTask<DocumentDto> HandleAsync(UploadDocumentCommand request, CancellationToken ct)
    {
        var (kbId, content, fileName, metadataJson, replace) = request;
        await guard.AssertManageAsync(kbId, ct);
        if (!await kbs.ExistsAsync(kbId, ct))
            throw new BusinessRuleException("知识库不存在");

        var ext = Path.GetExtension(fileName);
        if (!ExtensionMap.TryGetValue(ext, out var docType))
            throw new BusinessRuleException("仅支持 docx / pdf / xlsx / txt / md 格式");

        // 同名替换：只管"已入库"的同名文档——Failed 的没参与过查询，Disabled 的已经被摘除，
        // 都不构成"新旧并存"的查询污染，不需要替换语义介入。
        var superseded = await documents.ListIndexedByNameAsync(kbId, fileName, ct);
        if (superseded.Count > 0 && !replace)
            throw new BusinessRuleException(
                $"已存在同名已入库文档「{fileName}」。台账类文件更新重传时请勾选“替换旧版本”，" +
                "否则新旧两份数据会同时参与查询与统计。");
        if (superseded.Count > 1)
            throw new BusinessRuleException(
                $"存在 {superseded.Count} 份同名已入库文档，无法确定唯一替换目标，请先手动清理历史重复");

        var root = configuration["SmartKB:FileStoragePath"] ?? "AppData/files";
        var dir = Path.Combine(root, kbId.ToString(), DateTime.UtcNow.ToString("yyyyMM"));
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, $"{Guid.NewGuid():N}{ext}");

        var doc = new KbDocument
        {
            KbId = kbId,
            FileName = fileName,
            FilePath = filePath,
            DocType = docType,
            Status = DocumentStatus.Uploaded,
            MetadataJson = string.IsNullOrWhiteSpace(metadataJson) ? "{}" : metadataJson,
            UploadedBy = currentUser.UserId
        };

        try
        {
            await using (var output = File.Create(filePath))
                await content.CopyToAsync(output, ct);

            // 仅建档时锁定知识库，避免文件复制期间长时间占锁或删库后写入孤立文档。
            await using var tx = await kbs.BeginWriteAsync(kbId, ct);
            await guard.AssertManageAsync(kbId, ct);
            if (!await kbs.ExistsAsync(kbId, ct))
                throw new BusinessRuleException("知识库不存在");

            // 替换的顺序很重要：旧版本下线与新文档建档放在同一事务里（检索与台账立刻不可见，
            // 避免新旧并存的窗口），替换关系记在新文档上，由入库流水线收尾——成功删旧、失败恢复。
            // 同名拒绝发生在落盘之前，走到这里旧版本必定未受影响。
            if (superseded.Count == 1)
            {
                superseded[0].Status = DocumentStatus.Disabled;
                doc.ReplacesDocumentId = superseded[0].Id;
            }

            documents.Add(doc);
            await documents.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        catch
        {
            // 复制中断或建档失败时清理临时文件，保留原异常。
            DocumentFiles.TryDelete(filePath);
            throw;
        }

        // 建档后即使客户端断开也要入队。数据库队列按 Uploaded 状态自行认领。
        await queue.EnqueueAsync(doc.Id);
        return doc.ToDto(0);
    }
}
