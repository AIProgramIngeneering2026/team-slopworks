using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Storage;

public sealed record JobRecord(
    Guid Id,
    Job Job,
    string Language,
    string FilePath,
    string? IdempotencyKey,
    string RequestHash,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? CreationCorrelationId = null);
