namespace TeamSlopworks.Domain;

public static class SuggestionActions
{
    public const string AcceptResult = "accept_result";
    public const string ManualQualityCheck = "manual_quality_check";
    public const string CheckOcrProvider = "check_ocr_provider";
    public const string RequestBetterPdf = "request_better_pdf";
    public const string EscalatePipelineError = "escalate_pipeline_error";

    private static readonly HashSet<string> AllowedSet = new(StringComparer.Ordinal)
    {
        AcceptResult,
        ManualQualityCheck,
        CheckOcrProvider,
        RequestBetterPdf,
        EscalatePipelineError
    };

    public static IReadOnlySet<string> Allowed => AllowedSet;

    public static bool IsAllowed(string? action) =>
        !string.IsNullOrEmpty(action) && AllowedSet.Contains(action);
}

public static class OperatorDecisionChoices
{
    public const string Accept = "accept";
    public const string Reject = "reject";

    public static bool IsAllowed(string? choice) =>
        string.Equals(choice, Accept, StringComparison.Ordinal) ||
        string.Equals(choice, Reject, StringComparison.Ordinal);
}

public sealed record SuggestionEvidence(string Field, string Value);

public sealed record AgentSuggestion(
    string Action,
    string Reason,
    IReadOnlyList<SuggestionEvidence> Evidence,
    double Confidence);

public sealed record OperatorDecision(
    Guid SuggestionId,
    Guid JobId,
    string Choice,
    string Comment,
    DateTimeOffset DecidedAtUtc,
    string? CorrelationId = null);

public sealed record JobSuggestionRecord(
    Guid Id,
    Guid JobId,
    int AttemptNumber,
    AgentSuggestion Suggestion,
    DateTimeOffset CreatedAtUtc,
    string? CorrelationId = null,
    OperatorDecision? Decision = null);
