namespace TeamSlopworks.Infrastructure.Persistence.Entities;

public sealed class IdempotencyRecordEntity
{
    public string Key { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    public Guid JobId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }

    public JobEntity? Job { get; set; }
}
