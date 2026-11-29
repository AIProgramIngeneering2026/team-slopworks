namespace TeamSlopworks.Application.Storage;

public enum CreateJobStorageStatus
{
    Created,
    ExistingMatched,
    IdempotencyConflict
}

public sealed record CreateJobStorageResult(
    CreateJobStorageStatus Status,
    JobRecord? Job);
