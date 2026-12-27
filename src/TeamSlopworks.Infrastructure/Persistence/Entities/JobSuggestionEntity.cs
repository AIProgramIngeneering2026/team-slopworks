namespace TeamSlopworks.Infrastructure.Persistence.Entities;

public sealed class JobSuggestionEntity
{
    public Guid Id { get; set; }
    public Guid JobId { get; set; }
    public int AttemptNumber { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string EvidenceJson { get; set; } = "[]";
    public double Confidence { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public string? AnalysisCorrelationId { get; set; }

    public JobEntity? Job { get; set; }
    public OperatorDecisionEntity? Decision { get; set; }
}
