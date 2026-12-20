namespace TeamSlopworks.Infrastructure.Persistence.Entities;

public sealed class JobEntity
{
    public Guid Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string? IdempotencyKey { get; set; }
    public string RequestHash { get; set; } = string.Empty;
    public string? CreationCorrelationId { get; set; }
    public string? ResultText { get; set; }
    public long? ResultWordCount { get; set; }
    public long? ResultCharacterCount { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureDetail { get; set; }
    public string? FailureToolCode { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public ICollection<JobStatusHistoryEntity> StatusHistory { get; set; } = [];
}
