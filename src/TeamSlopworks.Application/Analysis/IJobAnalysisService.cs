using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Analysis;

public enum RequestAnalysisStatus
{
    Created,
    Existing,
    JobNotFound,
    JobNotCompleted,
    AgentTimeout,
    AgentInvalidResponse
}

public sealed record RequestAnalysisResult(
    RequestAnalysisStatus Status,
    JobSuggestionRecord? Record = null,
    string? FailureReason = null);

public enum GetAnalysisStatus
{
    Found,
    JobNotFound,
    SuggestionNotFound
}

public sealed record GetAnalysisResult(
    GetAnalysisStatus Status,
    JobSuggestionRecord? Record = null);

public enum SubmitDecisionStatus
{
    Saved,
    IdempotentReplay,
    JobNotFound,
    SuggestionNotFound,
    Conflict,
    InvalidParameters
}

public sealed record SubmitDecisionResult(
    SubmitDecisionStatus Status,
    JobSuggestionRecord? Record = null,
    string? ValidationField = null,
    string? ValidationMessage = null);

public interface IJobAnalysisService
{
    Task<RequestAnalysisResult> RequestAnalysisAsync(Guid jobId, string correlationId, CancellationToken ct);

    Task<GetAnalysisResult> GetAnalysisAsync(Guid jobId, CancellationToken ct);

    Task<SubmitDecisionResult> SubmitDecisionAsync(
        Guid jobId,
        Guid suggestionId,
        string choice,
        string comment,
        string correlationId,
        CancellationToken ct);
}
