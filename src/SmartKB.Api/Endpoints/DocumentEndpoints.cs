using HandlerR.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Application.Common;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Api.Audit;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.Documents;

namespace SmartKB.Api.Endpoints;

/// <summary>
/// 文档管理（挂在知识库下）。对应迁移前的 <c>DocumentsController</c>：
///   POST   /api/kbs/{kbId}/documents                      上传（multipart，admin/kb_manager）
///   GET    /api/kbs/{kbId}/documents                      列表
///   POST   /api/kbs/{kbId}/documents/{documentId}/retry   失败重试（admin/kb_manager）
///   DELETE /api/kbs/{kbId}/documents/{documentId}         删除（admin/kb_manager）
///   GET    /api/kbs/{kbId}/documents/{documentId}/grants  文档级授权查询
///   PUT    /api/kbs/{kbId}/documents/{documentId}/grants  全量覆盖授权（admin/kb_manager）
/// </summary>
public static class DocumentEndpoints
{
    /// <summary>单文件上限，等价于迁移前动作上的 <c>[RequestSizeLimit(50 * 1024 * 1024)]</c></summary>
    private const long MaxUploadBytes = 50L * 1024 * 1024;

    public static IEndpointRouteBuilder MapDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/kbs/{kbId:long}/documents")
            .RequireAuthorization()
            .AddEndpointFilter<AuditLogEndpointFilter>();

        group.MapPost("", Upload)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));
        group.MapGet("", GetList);

        group.MapPost("/{documentId:long}/retry", Retry)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));
        group.MapDelete("/{documentId:long}", Delete)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));
        group.MapPut("/{documentId:long}/enabled", SetEnabled)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));

        group.MapGet("/{documentId:long}/grants", GetGrants);
        group.MapPut("/{documentId:long}/grants", SetGrants)
            .RequireAuthorization(policy => policy.RequireRole(SystemRoles.Admin, SystemRoles.KbManager));

        return app;
    }

    /// <summary>
    /// 上传文档（multipart/form-data），文件字段为 <c>file</c>，可选元数据字段为 <c>metadataJson</c>。
    ///
    /// 文件大小限制和缺失文件时的行为沿用 MVC 版本：
    /// 1. <c>[RequestSizeLimit]</c> 是 MVC 资源过滤器，Minimal API 不执行，
    ///    因此必须在读表单之前手动设置 <see cref="IHttpMaxRequestBodySizeFeature"/>，
    ///    否则 30MB～50MB 的文件会被 Kestrel 默认上限提前拒绝（413），比迁移前更严；
    /// 2. <c>IFormFile</c> 改为手动读表单，但缺失 <c>file</c> 字段时仍按未处理异常走 500，
    ///    与迁移前一致（不额外转成 400）。
    /// </summary>
    private static async Task<IResult> Upload(
        HttpContext http, long kbId, ISender sender, CancellationToken ct)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxUploadBytes;

        var form = await http.Request.ReadFormAsync(ct);
        var file = form.Files["file"]!;
        if (file.Length == 0)
            throw new BusinessRuleException("文件为空");

        var metadataJson = form.TryGetValue("metadataJson", out var value) ? value.ToString() : null;

        // replace=true：同名已入库旧版本先下线，新文档入库成功后自动删除，失败自动恢复
        var replace = bool.TryParse(form["replace"].ToString(), out var r) && r;

        await using var stream = file.OpenReadStream();
        var result = await sender.SendAsync(new UploadDocumentCommand(kbId, stream, file.FileName, metadataJson, replace), ct);
        return Results.Ok(result);
    }

    /// <summary>文档列表（含解析状态与分块数）；应用层断言该库读权限</summary>
    private static async Task<IResult> GetList(long kbId, ISender sender, CancellationToken ct)
        => Results.Ok(await sender.SendAsync(new ListDocumentsQuery(kbId), ct));

    /// <summary>失败重试（应用层绑定 kbId 与 documentId 归属）</summary>
    private static async Task<IResult> Retry(long kbId, long documentId, ISender sender, CancellationToken ct)
    {
        await sender.SendAsync(new RetryDocumentCommand(kbId, documentId), ct);
        return Results.Ok(new { message = "已重新排队处理" });
    }

    /// <summary>删除文档（含向量与台账数据清理；应用层绑定归属）</summary>
    private static async Task<IResult> Delete(long kbId, long documentId, ISender sender, CancellationToken ct)
    {
        await sender.SendAsync(new DeleteDocumentCommand(kbId, documentId), ct);
        return Results.Ok(new { message = "文档已删除" });
    }

    /// <summary>软下线/恢复（向量保留，检索范围随状态增减；应用层绑定归属与状态校验）</summary>
    private static async Task<IResult> SetEnabled(
        long kbId, long documentId, [FromBody] SetEnabledDto dto, ISender sender,
        CancellationToken ct)
    {
        await sender.SendAsync(new SetEnabledDocumentCommand(kbId, documentId, dto.Enabled), ct);
        return Results.Ok(new { message = dto.Enabled ? "文档已恢复" : "文档已下线" });
    }

    /// <summary>文档级授权查询（仅 Manage 权限；无记录 = 跟随库权限）</summary>
    private static async Task<IResult> GetGrants(
        long kbId, long documentId, ISender sender, CancellationToken ct)
        => Results.Ok(await sender.SendAsync(new GetDocumentGrantsQuery(kbId, documentId), ct));

    /// <summary>全量覆盖文档级授权；传空列表即恢复"跟随库权限"</summary>
    private static async Task<IResult> SetGrants(
        long kbId, long documentId, [FromBody] SetDocumentGrantsDto dto,
        ISender sender, CancellationToken ct)
        => Results.Ok(await sender.SendAsync(new SetDocumentGrantsCommand(kbId, documentId, dto), ct));
}
