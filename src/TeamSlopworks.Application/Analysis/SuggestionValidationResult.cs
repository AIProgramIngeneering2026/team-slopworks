using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Analysis;

public sealed record SuggestionValidationResult(
    bool IsValid,
    AgentSuggestion? Suggestion,
    string? FailureReason);
