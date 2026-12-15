using System.Text.Json;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Dtos;
using SmartKB.Domain.Entities;
using SmartKB.Domain.Enums;

namespace SmartKB.Application.Services;

public interface IKnowledgeBaseService
{
    Task<List<KnowledgeBaseDto>> GetListAsync(long userId, bool isAdmin);
    Task<KnowledgeBaseDto> CreateAsync(SaveKnowledgeBaseRequest request);
    Task<KnowledgeBaseDto> UpdateAsync(long id, SaveKnowledgeBaseRequest request);
    Task DeleteAsync(long id);
}

/// <summary>
/// 知识库管理：字段 schema 用 JSON 数组存储，保存前做结构校验。
/// 变更与删除在服务层强制授权，控制器只保留角色粗筛。
/// </summary>
public class KnowledgeBaseService(
    IKnowledgeBaseStore kbs,
    IPermissionStore permissions,
    IUserStore users,
    IKbAccessGuard guard,
    ICurrentUser currentUser) : IKnowledgeBaseService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { AllowTrailingCommas = true };

    public async Task<List<KnowledgeBaseDto>> GetListAsync(long userId, bool isAdmin)
    {
        // 非管理员只看到被授权的库（用户直授权或角色授权）
        IReadOnlyCollection<long> roleIds = isAdmin
            ? []
            : await users.ListRoleIdsAsync(userId);

        var rows = await kbs.ListAsync(userId, roleIds, isAdmin);
        return rows.Select(r => ToDto(r.Entity, r.DocumentCount)).ToList();
    }

    public async Task<KnowledgeBaseDto> CreateAsync(SaveKnowledgeBaseRequest request)
    {
        ValidateSchema(request.FieldSchemaJson);
        if (await kbs.AnyByNameAsync(request.Name))
            throw new BusinessRuleException($"知识库 {request.Name} 已存在");

        var kb = new KnowledgeBase
        {
            Name = request.Name,
            Description = request.Description,
            FieldSchemaJson = request.FieldSchemaJson,
            EnableLedger = request.EnableLedger
        };
        kbs.Add(kb);

        // 「库 + 创建者 Manage 授权」必须原子落库，且不再区分是否 IsAdmin。
        // 旧实现只在 !IsAdmin 时补授权、且分两次 SaveChanges：
        //   1) 第二步失败会留下"库存在但没有授权"的孤儿库 —— 非管理员列表恒为空；
        //   2) 管理员建库不留授权，账号后续被降级为普通用户后，连自己建的库都看不见。
        // 管理员本来就不过滤列表，多一条自己的授权记录没有任何副作用。
        await using var tx = await kbs.BeginTransactionAsync(); // InMemory（单测）不支持事务时返回 null
        try
        {
            await kbs.SaveChangesAsync(); // 先拿 kb.Id
            permissions.Add(new KbPermission
            {
                KbId = kb.Id,
                UserId = currentUser.UserId,
                Level = PermissionLevel.Manage
            });
            await kbs.SaveChangesAsync(); // 同一工作单元，提交本次新增的授权
            if (tx is not null) await tx.CommitAsync();
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            throw;
        }

        return ToDto(kb, 0);
    }

    public async Task<KnowledgeBaseDto> UpdateAsync(long id, SaveKnowledgeBaseRequest request)
    {
        await guard.AssertManageAsync(id);
        ValidateSchema(request.FieldSchemaJson);

        var kb = await kbs.FindWithDocumentsAsync(id)
            ?? throw new BusinessRuleException("知识库不存在");

        if (kb.Name != request.Name && await kbs.AnyByNameAsync(request.Name))
            throw new BusinessRuleException($"知识库 {request.Name} 已存在");

        kb.Name = request.Name;
        kb.Description = request.Description;
        kb.FieldSchemaJson = request.FieldSchemaJson;
        kb.EnableLedger = request.EnableLedger;
        await kbs.SaveChangesAsync();
        return ToDto(kb, kb.Documents.Count);
    }

    public Task DeleteAsync(long id)
    {
        // 删库是系统级操作，维持原有的"仅 admin"语义，服务层再兜一层
        guard.AssertAdmin();
        return DeleteCoreAsync(id);
    }

    private async Task DeleteCoreAsync(long id)
    {
        var kb = await kbs.FindWithDocumentsAsync(id)
            ?? throw new BusinessRuleException("知识库不存在");

        if (kb.Documents.Count > 0)
            throw new BusinessRuleException($"该库仍有 {kb.Documents.Count} 个文档，请先清空（避免向量孤儿数据）");

        kbs.Remove(kb);
        await kbs.SaveChangesAsync();
    }

    /// <summary>校验字段 schema：合法 JSON 数组，元素含 name/label/type，name 不重复</summary>
    private static void ValidateSchema(string schemaJson)
    {
        List<JsonElement> fields;
        try
        {
            fields = JsonSerializer.Deserialize<List<JsonElement>>(schemaJson, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            throw new BusinessRuleException("字段定义不是合法的 JSON 数组");
        }

        var names = new HashSet<string>();
        foreach (var f in fields)
        {
            if (f.ValueKind != JsonValueKind.Object ||
                !f.TryGetProperty("name", out var n) || string.IsNullOrWhiteSpace(n.GetString()) ||
                !f.TryGetProperty("label", out var l) || string.IsNullOrWhiteSpace(l.GetString()))
                throw new BusinessRuleException("字段定义元素必须包含非空 name 与 label");

            var type = f.TryGetProperty("type", out var t) ? t.GetString() : "string";
            if (type is not ("string" or "number" or "date"))
                throw new BusinessRuleException("字段 type 仅支持 string / number / date");

            if (!names.Add(n.GetString()!))
                throw new BusinessRuleException($"字段 name 重复：{n.GetString()}");
        }
    }

    private static KnowledgeBaseDto ToDto(KnowledgeBase kb, int docCount) =>
        new(kb.Id, kb.Name, kb.Description, kb.FieldSchemaJson, kb.EnableLedger, kb.CreatedAt, docCount);
}
