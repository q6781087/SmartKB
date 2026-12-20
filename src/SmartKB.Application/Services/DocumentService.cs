using Microsoft.Extensions.Configuration;
using SmartKB.Abstractions.Ingestion;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;
using SmartKB.Domain.Entities;
using SmartKB.Domain.Enums;

namespace SmartKB.Application.Services;

public interface IDocumentService
{
    /// <summary>上传文档：权限断言 → 校验 → 落盘 → 建档 → 入处理队列</summary>
    Task<DocumentDto> UploadAsync(long kbId, Stream fileStream, string fileName, long userId, string? metadataJson);

    Task<List<DocumentDto>> GetListAsync(long kbId);

    /// <summary>失败重试（仅 Failed 状态；documentId 必须属于 kbId）</summary>
    Task RetryAsync(long kbId, long documentId);

    /// <summary>删除文档（含向量与台账清理；documentId 必须属于 kbId）</summary>
    Task DeleteAsync(long kbId, long documentId);

    /// <summary>
    /// 软下线：仅 Indexed 可停用。向量与原文件全部保留，不参与检索，恢复零成本。
    /// 临时摘除一份文档（改版期间、待复核）不该以物理删除为代价——删了就要重新上传、
    /// 重新解析、重新配授权。
    /// </summary>
    Task SetEnabledAsync(long kbId, long documentId, bool enabled, CancellationToken ct = default);

    /// <summary>文档级授权查询（仅 Manage 权限）</summary>
    Task<DocumentGrantsDto> GetGrantsAsync(long kbId, long documentId, CancellationToken ct = default);

    /// <summary>全量覆盖文档级授权；传空列表即恢复"跟随库权限"</summary>
    Task<DocumentGrantsDto> SetGrantsAsync(
        long kbId, long documentId, SetDocumentGrantsDto dto, CancellationToken ct = default);
}

/// <summary>
/// 文档管理：上传走异步流水线，状态实时流转。
/// 权限在服务层强制（IKbAccessGuard），控制器只负责取参数——防止绕过控制器或跨库传 id。
/// 文档级授权（v1.6）：有授权记录的文档仅白名单用户/角色可见（Manage 权限与管理员不受限）。
/// </summary>
public class DocumentService(
    IDocumentStore documents,
    IKnowledgeBaseStore kbs,
    IUserStore users,
    IRoleStore roles,
    IDocumentQueue queue,
    IConfiguration configuration,
    IKbAccessGuard guard,
    ICurrentUser currentUser) : IDocumentService
{
    private static readonly Dictionary<string, DocumentType> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = DocumentType.Docx,
        [".pdf"] = DocumentType.Pdf,
        [".xlsx"] = DocumentType.Xlsx,
        [".txt"] = DocumentType.Txt,
        [".md"] = DocumentType.Md
    };

    public async Task<DocumentDto> UploadAsync(
        long kbId, Stream fileStream, string fileName, long userId, string? metadataJson)
    {
        await guard.AssertManageAsync(kbId);

        var kb = await kbs.FindAsync(kbId)
            ?? throw new BusinessRuleException("知识库不存在");

        var ext = Path.GetExtension(fileName);
        if (!ExtensionMap.TryGetValue(ext, out var docType))
            throw new BusinessRuleException("仅支持 docx / pdf / xlsx / txt / md 格式");

        // 保存目录：{FileStoragePath}/{kbId}/{yyyyMM}/{guid}{ext}
        var root = configuration["SmartKB:FileStoragePath"] ?? "AppData/files";
        var dir = Path.Combine(root, kbId.ToString(), DateTime.UtcNow.ToString("yyyyMM"));
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, $"{Guid.NewGuid():N}{ext}");

        await using (fileStream)
        await using (var output = File.Create(filePath))
        {
            await fileStream.CopyToAsync(output);
        }

        var doc = new KbDocument
        {
            KbId = kbId,
            FileName = fileName,
            FilePath = filePath,
            DocType = docType,
            Status = DocumentStatus.Uploaded,
            MetadataJson = string.IsNullOrWhiteSpace(metadataJson) ? "{}" : metadataJson,
            UploadedBy = userId
        };
        documents.Add(doc);
        await documents.SaveChangesAsync();

        await queue.EnqueueAsync(doc.Id);

        return ToDto(doc, 0);
    }

    public async Task<List<DocumentDto>> GetListAsync(long kbId)
    {
        await guard.AssertReadAsync(kbId);

        // 文档级授权：Manage 权限/管理员看全量；只读用户看不到"被设了白名单且不含自己"的文档
        var canManage = await guard.CanManageAsync(kbId);
        IReadOnlyCollection<long> roleIds = canManage
            ? []
            : await users.ListRoleIdsAsync(currentUser.UserId);

        var rows = await documents.ListAsync(kbId, currentUser.UserId, roleIds, canManage);
        return rows.Select(r => ToDto(r.Entity, r.ChunkCount)).ToList();
    }

    public async Task RetryAsync(long kbId, long documentId)
    {
        await guard.AssertManageAsync(kbId);

        // 归属绑定：documentId 必须属于 kbId，杜绝跨库操作
        var doc = await FindAsync(kbId, documentId);

        if (doc.Status != DocumentStatus.Failed)
            throw new BusinessRuleException("仅失败状态的文档可重试");

        doc.Status = DocumentStatus.Uploaded;
        doc.ErrorMessage = null;
        await documents.SaveChangesAsync();

        await queue.EnqueueAsync(doc.Id);
    }

    public async Task DeleteAsync(long kbId, long documentId)
    {
        await using var modelLock = await documents.AcquireModelLockAsync(exclusive: true);
        await guard.AssertManageAsync(kbId);

        // 归属绑定：documentId 必须属于 kbId
        var doc = await FindAsync(kbId, documentId);

        // 清理向量、台账与文档级授权数据
        await documents.DeleteRelatedAsync(documentId);
        documents.Remove(doc);
        await documents.SaveChangesAsync();

        // 清理物理文件（失败不阻塞，磁盘清理兜底）
        try
        {
            if (File.Exists(doc.FilePath)) File.Delete(doc.FilePath);
        }
        catch (IOException) { /* 忽略：文件被占用等场景 */ }
    }

    public async Task SetEnabledAsync(long kbId, long documentId, bool enabled, CancellationToken ct = default)
    {
        await guard.AssertManageAsync(kbId);
        var doc = await FindAsync(kbId, documentId);

        // 状态校验写明目的：仅 Indexed 可停用——Parsing 中的文档停用了会被
        // 入库流水线盖回 Indexed（状态流转以流水线为准）；Failed 文档本来就不参与检索。
        if (enabled)
        {
            if (doc.Status != DocumentStatus.Disabled)
                throw new BusinessRuleException("仅已下线的文档可恢复");
            doc.Status = DocumentStatus.Indexed;
        }
        else
        {
            if (doc.Status != DocumentStatus.Indexed)
                throw new BusinessRuleException("仅已入库的文档可下线");
            doc.Status = DocumentStatus.Disabled;
        }

        await documents.SaveChangesAsync(ct);
    }

    public async Task<DocumentGrantsDto> GetGrantsAsync(
        long kbId, long documentId, CancellationToken ct = default)
    {
        await guard.AssertManageAsync(kbId);
        await FindAsync(kbId, documentId);

        var grants = await documents.ListGrantsAsync(documentId, ct: ct);
        return await BuildGrantsDtoAsync(documentId, grants, ct);
    }

    public async Task<DocumentGrantsDto> SetGrantsAsync(
        long kbId, long documentId, SetDocumentGrantsDto dto, CancellationToken ct = default)
    {
        await guard.AssertManageAsync(kbId);
        await FindAsync(kbId, documentId);

        var userIds = (dto.UserIds ?? []).Distinct().ToList();
        var roleIds = (dto.RoleIds ?? []).Distinct().ToList();
        if (userIds.Count > 200 || roleIds.Count > 100)
            throw new BusinessRuleException("单个文档最多授权 200 个用户 / 100 个角色");

        // 防 dangling：目标必须真实存在（不做静默忽略，避免管理员以为授权成功）
        var validUsers = await users.ListExistingIdsAsync(userIds, ct);
        if (validUsers.Count != userIds.Count)
            throw new BusinessRuleException("授权用户不存在或已删除");

        var validRoles = await roles.ListExistingIdsAsync(roleIds, ct);
        if (validRoles.Count != roleIds.Count)
            throw new BusinessRuleException("授权角色不存在或已删除");

        var existing = await documents.ListGrantsAsync(documentId, tracking: true, ct: ct);
        documents.RemoveGrants(existing);
        documents.AddGrants(userIds.Select(uid => new KbDocumentGrant
        {
            DocumentId = documentId, UserId = uid, CreatedAt = DateTime.UtcNow
        }));
        documents.AddGrants(roleIds.Select(rid => new KbDocumentGrant
        {
            DocumentId = documentId, RoleId = rid, CreatedAt = DateTime.UtcNow
        }));
        await documents.SaveChangesAsync(ct);

        return await GetGrantsAsync(kbId, documentId, ct);
    }

    private async Task<DocumentGrantsDto> BuildGrantsDtoAsync(
        long documentId, List<KbDocumentGrant> grants, CancellationToken ct)
    {
        var userOptions = await users.ListGrantOptionsAsync(500, ct);
        var roleOptions = await roles.ListGrantOptionsAsync(ct);

        return new DocumentGrantsDto(
            documentId,
            grants.Where(g => g.UserId.HasValue).Select(g => g.UserId!.Value).Distinct().ToList(),
            grants.Where(g => g.RoleId.HasValue).Select(g => g.RoleId!.Value).Distinct().ToList(),
            userOptions.Select(u => new ToolGrantOptionDto(u.Id, u.DisplayName + "（" + u.Username + "）")).ToList(),
            roleOptions.Select(r => new ToolGrantOptionDto(r.Id, r.Name)).ToList());
    }

    /// <summary>归属绑定：documentId 必须属于 kbId，杜绝跨库操作</summary>
    private async Task<KbDocument> FindAsync(long kbId, long documentId) =>
        await documents.FindOwnedAsync(kbId, documentId)
        ?? throw new BusinessRuleException("文档不存在或不属于该知识库");

    private static DocumentDto ToDto(KbDocument d, int chunkCount) =>
        new(d.Id, d.KbId, d.FileName, d.DocType, d.Status,
            d.ErrorMessage, d.CreatedAt, d.IndexedAt, chunkCount);
}
