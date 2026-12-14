using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmartKB.AI.Evaluation;
using SmartKB.Api;
using SmartKB.Domain.Entities;
using SmartKB.Infrastructure;

namespace SmartKB.Api.Controllers;

/// <summary>评测集管理与评测运行（仅管理员）。评测跑检索层指标：HitRate@K 与 MRR。</summary>
[ApiController]
[Authorize]
[Route("api/eval")]
public class EvalController(SmartKbDbContext db, EvalRunner runner) : ControllerBase
{
    private bool IsNotAdmin => !User.IsAdmin();

    // ---------- 用例管理 ----------

    /// <summary>评测用例列表（按库过滤）</summary>
    [HttpGet("cases")]
    public async Task<IActionResult> GetCases(
        [FromQuery] long? kbId = null, CancellationToken ct = default)
    {
        if (IsNotAdmin) return Forbid();

        var query = db.EvalCases.AsNoTracking().OrderBy(c => c.Id);
        var cases = kbId is null
            ? await query.ToListAsync(ct)
            : await query.Where(c => c.KnowledgeBaseId == kbId).ToListAsync(ct);

        return Ok(cases.Select(c => new EvalCaseDto(
            c.Id, c.KnowledgeBaseId, c.Question,
            ParseIds(c.ExpectedDocIdsJson), ParseStrings(c.ExpectedKeywordsJson),
            c.Note, c.CreatedAt)));
    }

    /// <summary>新增/更新评测用例（id 为空则新建）</summary>
    [HttpPost("cases")]
    public async Task<IActionResult> UpsertCase([FromBody] EvalCaseUpsertDto dto, CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(dto.Question)) return BadRequest("question 不能为空");
        if (dto.ExpectedDocIds.Count == 0) return BadRequest("至少指定一个应命中的文档");

        EvalCase entity;
        if (dto.Id is long id)
        {
            entity = await db.EvalCases.FindAsync([id], ct);
            if (entity is null) return NotFound();
        }
        else
        {
            entity = new EvalCase();
            db.EvalCases.Add(entity);
        }

        entity.KnowledgeBaseId = dto.KnowledgeBaseId;
        entity.Question = dto.Question.Trim();
        entity.ExpectedDocIdsJson = JsonSerializer.Serialize(dto.ExpectedDocIds.Distinct().ToList());
        entity.ExpectedKeywordsJson = JsonSerializer.Serialize(dto.ExpectedKeywords ?? []);
        entity.Note = dto.Note;
        await db.SaveChangesAsync(ct);

        return Ok(new { entity.Id });
    }

    [HttpDelete("cases/{id:long}")]
    public async Task<IActionResult> DeleteCase(long id, CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        var entity = await db.EvalCases.FindAsync([id], ct);
        if (entity is null) return NotFound();
        db.EvalCases.Remove(entity);
        await db.SaveChangesAsync(ct);
        return Ok();
    }

    // ---------- 评测运行 ----------

    /// <summary>跑一轮评测（caseIds 为空则跑全部；口径快照进结果）</summary>
    [HttpPost("runs")]
    public async Task<IActionResult> Run(
        [FromBody] EvalRunRequestDto dto, CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();

        var run = await runner.RunAsync(dto?.CaseIds,
            User.FindFirstValue(ClaimTypes.Name) ?? "unknown", ct);
        return Ok(new EvalRunDto(
            run.Id, run.TopK, run.CaseCount, run.HitRate, run.Mrr,
            run.DurationMs, JsonDocument.Parse(run.DetailsJson).RootElement.Clone(),
            run.TriggeredBy, run.CreatedAt));
    }

    /// <summary>评测历史（最近优先）</summary>
    [HttpGet("runs")]
    public async Task<IActionResult> GetRuns(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        if (IsNotAdmin) return Forbid();

        var total = await db.EvalRuns.CountAsync(ct);
        var runs = await db.EvalRuns.AsNoTracking()
            .OrderByDescending(r => r.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);

        return Ok(new
        {
            total,
            items = runs.Select(r => new EvalRunDto(
                r.Id, r.TopK, r.CaseCount, r.HitRate, r.Mrr,
                r.DurationMs, JsonDocument.Parse(r.DetailsJson).RootElement.Clone(),
                r.TriggeredBy, r.CreatedAt))
        });
    }

    private static List<long> ParseIds(string json)
    {
        try { return JsonSerializer.Deserialize<List<long>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static List<string> ParseStrings(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}

public record EvalCaseDto(
    long Id, long KnowledgeBaseId, string Question,
    List<long> ExpectedDocIds, List<string> ExpectedKeywords,
    string? Note, DateTime CreatedAt);

public record EvalCaseUpsertDto(
    long? Id, long KnowledgeBaseId, string Question,
    List<long> ExpectedDocIds, List<string>? ExpectedKeywords, string? Note);

public record EvalRunRequestDto(List<long>? CaseIds);

public record EvalRunDto(
    long Id, int TopK, int CaseCount, double HitRate, double Mrr,
    int DurationMs, JsonElement Details, string TriggeredBy, DateTime CreatedAt);
