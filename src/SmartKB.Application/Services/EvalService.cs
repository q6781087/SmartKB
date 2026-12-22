using System.Text.Json;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Evaluation;
using SmartKB.Abstractions.Persistence;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;

namespace SmartKB.Application.Services;

public interface IEvalService
{
    Task<List<EvalCaseDto>> GetCasesAsync(long? kbId, CancellationToken ct);
    Task<long?> UpsertCaseAsync(EvalCaseUpsertDto dto, CancellationToken ct);
    Task<bool> DeleteCaseAsync(long id, CancellationToken ct);
    Task<EvalRunDto> RunAsync(List<long>? caseIds, string triggeredBy, CancellationToken ct);
    Task<(int Total, List<EvalRunDto> Items)> GetRunsAsync(int page, int pageSize, CancellationToken ct);
    Task<AnswerRunDto> RunAnswerAsync(List<long>? caseIds, string triggeredBy, CancellationToken ct);
    Task<(int Total, List<AnswerRunDto> Items)> GetAnswerRunsAsync(int page, int pageSize, CancellationToken ct);
}

public sealed class EvalService(IEvalStore store, IEvalRunner runner, IAnswerEvalRunner answerRunner, ICurrentUser user) : IEvalService
{
    /// <summary>关键词数量上限。回答层评测会把关键词拼进裁判提示词，不设上限的列表会把每轮判分都变成事故</summary>
    public const int MaxKeywords = 10;

    /// <summary>单个关键词长度上限（字符）</summary>
    public const int MaxKeywordLength = 50;
    // 评测检索不按普通用户的文档白名单过滤，必须在应用层限制为管理员。
    private void RequireAdmin()
    {
        if (!user.IsAuthenticated || !user.IsAdmin) throw new ForbiddenException();
    }

    public async Task<List<EvalCaseDto>> GetCasesAsync(long? kbId, CancellationToken ct)
    {
        RequireAdmin();
        var cases = await store.ListCasesAsync(kbId, null, ct);
        return cases.Select(c => new EvalCaseDto(c.Id, c.KnowledgeBaseId, c.Question,
            JsonSerializer.Deserialize<List<long>>(c.ExpectedDocIdsJson) ?? [],
            JsonSerializer.Deserialize<List<string>>(c.ExpectedKeywordsJson) ?? [],
            c.Note, c.CreatedAt)).ToList();
    }

    public async Task<long?> UpsertCaseAsync(EvalCaseUpsertDto dto, CancellationToken ct)
    {
        RequireAdmin();
        if (string.IsNullOrWhiteSpace(dto.Question)) throw new BusinessRuleException("question 不能为空");
        if (dto.ExpectedDocIds is not { Count: > 0 }) throw new BusinessRuleException("至少指定一个应命中的文档");
        var question = dto.Question.Trim();
        if (question.EnumerateRunes().Count() > 500 || dto.Note?.EnumerateRunes().Count() > 500)
            throw new BusinessRuleException("问题和备注分别不能超过 500 个字符");

        var item = dto.Id is long id ? await store.FindCaseAsync(id, ct) : new EvalCase();
        if (item is null) return null;
        if (dto.Id is null) store.AddCase(item);
        item.KnowledgeBaseId = dto.KnowledgeBaseId;
        item.Question = question;

        // 关键词清洗要在这里做：Trim（" 更换周期 " 带空格永远判不中）、去空串、去重、限上限。
        // 此前直接序列化存储，超长列表一路写进 jsonb，直到回答层评测把它拼进裁判提示词才爆出来
        var keywords = (dto.ExpectedKeywords ?? [])
            .Select(k => k.Trim())
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keywords.Count > MaxKeywords)
            throw new BusinessRuleException($"关键词最多 {MaxKeywords} 个");
        if (keywords.Any(k => k.Length > MaxKeywordLength))
            throw new BusinessRuleException($"单个关键词不能超过 {MaxKeywordLength} 个字符");

        item.ExpectedDocIdsJson = JsonSerializer.Serialize(dto.ExpectedDocIds.Distinct());
        item.ExpectedKeywordsJson = JsonSerializer.Serialize(keywords);
        item.Note = dto.Note;
        await store.SaveChangesAsync(ct);
        return item.Id;
    }

    public async Task<bool> DeleteCaseAsync(long id, CancellationToken ct)
    {
        RequireAdmin();
        var item = await store.FindCaseAsync(id, ct);
        if (item is null) return false;
        store.RemoveCase(item);
        await store.SaveChangesAsync(ct);
        return true;
    }

    public async Task<EvalRunDto> RunAsync(List<long>? caseIds, string triggeredBy, CancellationToken ct)
    {
        RequireAdmin();
        var cases = await store.ListCasesAsync(null, caseIds, ct);
        var run = await runner.RunAsync(cases, triggeredBy, ct);
        store.AddRun(run);
        await store.SaveChangesAsync(ct);
        return ToDto(run);
    }

    public async Task<(int Total, List<EvalRunDto> Items)> GetRunsAsync(int page, int pageSize, CancellationToken ct)
    {
        RequireAdmin();
        if (page < 1 || pageSize < 1 || (long)(page - 1) * pageSize > int.MaxValue)
            throw new BusinessRuleException("分页参数无效");
        var (total, runs) = await store.ListRunsAsync((page - 1) * pageSize, pageSize, ct);
        return (total, runs.Select(ToDto).ToList());
    }

    // 历史 jsonb 明细以 PascalCase 存储，交由 API 的统一序列化策略输出 camelCase。
    private static EvalRunDto ToDto(EvalRun run) => new(
        run.Id, run.TopK, run.CaseCount, run.HitRate, run.Mrr, run.DurationMs,
        JsonSerializer.Deserialize<List<EvalCaseResult>>(run.DetailsJson) ?? [],
        run.TriggeredBy, run.CreatedAt);

    /// <summary>回答层评测：每题烧两次 LLM（生成答案 + 裁判），比检索层贵得多，分开入口</summary>
    public async Task<AnswerRunDto> RunAnswerAsync(List<long>? caseIds, string triggeredBy, CancellationToken ct)
    {
        RequireAdmin();
        var cases = await store.ListCasesAsync(null, caseIds, ct);
        var run = await answerRunner.RunAsync(cases, triggeredBy, ct);
        store.AddAnswerRun(run);
        await store.SaveChangesAsync(ct);
        return ToAnswerDto(run);
    }

    public async Task<(int Total, List<AnswerRunDto> Items)> GetAnswerRunsAsync(int page, int pageSize, CancellationToken ct)
    {
        RequireAdmin();
        if (page < 1 || pageSize < 1 || (long)(page - 1) * pageSize > int.MaxValue)
            throw new BusinessRuleException("分页参数无效");
        var (total, runs) = await store.ListAnswerRunsAsync((page - 1) * pageSize, pageSize, ct);
        return (total, runs.Select(ToAnswerDto).ToList());
    }

    private static AnswerRunDto ToAnswerDto(EvalAnswerRun run) => new(
        run.Id, run.TopK, run.CaseCount, run.KeywordPassRate, run.AnswerPassRate,
        run.JudgeErrorCount, run.Model, run.DurationMs,
        JsonSerializer.Deserialize<List<AnswerCaseResult>>(run.DetailsJson) ?? [],
        run.TriggeredBy, run.CreatedAt);
}
