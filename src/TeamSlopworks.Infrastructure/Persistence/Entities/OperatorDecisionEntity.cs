namespace TeamSlopworks.Infrastructure.Persistence.Entities;

public sealed class OperatorDecisionEntity
{
    public Guid SuggestionId { get; set; }
    public Guid JobId { get; set; }
    public string Choice { get; set; } = string.Empty;
    public string Comment { get; set; } = string.Empty;
    public DateTimeOffset DecidedAtUtc { get; set; }
    public string? DecisionCorrelationId { get; set; }

    public JobSuggestionEntity? Suggestion { get; set; }
}
