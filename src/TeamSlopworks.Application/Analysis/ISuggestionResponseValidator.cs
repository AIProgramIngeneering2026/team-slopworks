namespace TeamSlopworks.Application.Analysis;

public interface ISuggestionResponseValidator
{
    SuggestionValidationResult Validate(string rawJson, JobAnalysisToolInput input);
}
