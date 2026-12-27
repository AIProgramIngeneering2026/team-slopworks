using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Analysis;

public enum RecordDecisionStorageStatus
{
    Saved,
    IdempotentReplay,
    Conflict,
    NotFound
}

public sealed record RecordDecisionStorageResult(
    RecordDecisionStorageStatus Status,
    JobSuggestionRecord? Suggestion);

public interface IJobSuggestionRepository
{
    Task<JobSuggestionRecord?> GetByJobIdAsync(Guid jobId, int attemptNumber, CancellationToken cancellationToken);

    Task<(JobSuggestionRecord Record, bool Created)> SaveOrGetSuggestionAsync(
        JobSuggestionRecord candidate,
        CancellationToken cancellationToken);

    Task<RecordDecisionStorageResult> RecordDecisionAsync(
        Guid jobId,
        Guid suggestionId,
        string choice,
        string comment,
        string? correlationId,
        CancellationToken cancellationToken);
}
