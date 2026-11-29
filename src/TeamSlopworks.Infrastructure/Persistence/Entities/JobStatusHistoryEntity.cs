namespace TeamSlopworks.Infrastructure.Persistence.Entities;

public sealed class JobStatusHistoryEntity
{
    public long Id { get; set; }
    public Guid JobId { get; set; }
    public string? FromStatus { get; set; }
    public string ToStatus { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset ChangedAtUtc { get; set; }

    public JobEntity? Job { get; set; }
}
