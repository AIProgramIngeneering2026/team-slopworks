using System.Globalization;

namespace TeamSlopworks.Application.Analysis;

public sealed record JobAnalysisToolInput(
    Guid JobId,
    int AttemptNumber,
    string Status,
    string Language,
    long? WordCount,
    long? CharacterCount,
    string? ErrorCode)
{
    public IReadOnlyDictionary<string, string> ToAllowedFacts()
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["job_id"] = JobId.ToString("D"),
            ["attempt_number"] = AttemptNumber.ToString(CultureInfo.InvariantCulture),
            ["status"] = Status,
            ["language"] = Language
        };

        if (WordCount.HasValue)
        {
            facts["word_count"] = WordCount.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (CharacterCount.HasValue)
        {
            facts["character_count"] = CharacterCount.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(ErrorCode))
        {
            facts["error_code"] = ErrorCode;
        }

        return facts;
    }
}
