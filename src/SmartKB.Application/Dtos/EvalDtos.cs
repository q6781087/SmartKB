using SmartKB.Abstractions.Evaluation;

namespace SmartKB.Application.Dtos;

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
    int DurationMs, List<EvalCaseResult> Details, string TriggeredBy, DateTime CreatedAt);

public record AnswerRunDto(
    long Id, int TopK, int CaseCount, double KeywordPassRate, double AnswerPassRate,
    int JudgeErrorCount, string Model, int DurationMs,
    List<AnswerCaseResult> Details, string TriggeredBy, DateTime CreatedAt);
