using System.Text.Json;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Analysis;

public sealed class SuggestionResponseValidator : ISuggestionResponseValidator
{
    private static readonly JsonSerializerOptions EvidenceJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> AllowedRootProperties = new(StringComparer.Ordinal)
    {
        "action",
        "reason",
        "evidence",
        "confidence"
    };

    private static readonly HashSet<string> AllowedEvidenceProperties = new(StringComparer.Ordinal)
    {
        "field",
        "value"
    };

    public SuggestionValidationResult Validate(string rawJson, JobAnalysisToolInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        try
        {
            return ValidateJson(rawJson, input);
        }
        catch (InvalidOperationException)
        {
            // JsonDocument decodes escaped strings lazily and rejects unpaired surrogates on access.
            return Invalid("invalid_json");
        }
    }

    private static SuggestionValidationResult ValidateJson(string rawJson, JobAnalysisToolInput input)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return Invalid("empty_response");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawJson);
        }
        catch (JsonException)
        {
            return Invalid("invalid_json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Invalid("root_not_object");
            }

            var seenRootProperties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!AllowedRootProperties.Contains(property.Name))
                {
                    return Invalid($"unexpected_property:{property.Name}");
                }

                if (!seenRootProperties.Add(property.Name))
                {
                    return Invalid($"duplicate_property:{property.Name}");
                }
            }

            if (!root.TryGetProperty("action", out var actionElement) ||
                actionElement.ValueKind != JsonValueKind.String)
            {
                return Invalid("missing_or_invalid_action");
            }

            var action = actionElement.GetString();
            if (!SuggestionActions.IsAllowed(action))
            {
                return Invalid($"disallowed_action:{action}");
            }

            if (!root.TryGetProperty("reason", out var reasonElement) ||
                reasonElement.ValueKind != JsonValueKind.String)
            {
                return Invalid("missing_or_invalid_reason");
            }

            var reason = reasonElement.GetString();
            if (string.IsNullOrWhiteSpace(reason))
            {
                return Invalid("empty_reason");
            }

            if (reason.Length > 1000)
            {
                return Invalid("reason_too_long");
            }

            if (reason.Contains('\0'))
            {
                return Invalid("invalid_reason");
            }

            if (!root.TryGetProperty("confidence", out var confidenceElement) ||
                confidenceElement.ValueKind != JsonValueKind.Number ||
                !confidenceElement.TryGetDouble(out var confidence) ||
                !double.IsFinite(confidence) ||
                confidence < 0.0 ||
                confidence > 1.0)
            {
                return Invalid("invalid_confidence");
            }

            if (!root.TryGetProperty("evidence", out var evidenceElement) ||
                evidenceElement.ValueKind != JsonValueKind.Array)
            {
                return Invalid("missing_or_invalid_evidence");
            }

            var allowedFacts = input.ToAllowedFacts();
            var evidenceList = new List<SuggestionEvidence>();

            foreach (var item in evidenceElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    return Invalid("invalid_evidence_item");
                }

                var seenEvidenceProps = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in item.EnumerateObject())
                {
                    if (!AllowedEvidenceProperties.Contains(prop.Name))
                    {
                        return Invalid($"unexpected_evidence_property:{prop.Name}");
                    }

                    if (!seenEvidenceProps.Add(prop.Name))
                    {
                        return Invalid($"duplicate_evidence_property:{prop.Name}");
                    }
                }

                if (!item.TryGetProperty("field", out var fieldElement) ||
                    fieldElement.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("value", out var valueElement) ||
                    valueElement.ValueKind != JsonValueKind.String)
                {
                    return Invalid("invalid_evidence_fields");
                }

                var field = fieldElement.GetString();
                var value = valueElement.GetString();
                if (string.IsNullOrWhiteSpace(field) || string.IsNullOrWhiteSpace(value))
                {
                    return Invalid("empty_evidence_field_or_value");
                }

                if (!allowedFacts.TryGetValue(field, out var expectedValue) ||
                    !string.Equals(expectedValue, value, StringComparison.Ordinal))
                {
                    return Invalid($"evidence_mismatch:{field}");
                }

                evidenceList.Add(new SuggestionEvidence(field, value));
            }

            if (evidenceList.Count == 0)
            {
                return Invalid("empty_evidence");
            }

            // The PostgreSQL column for serialized evidence has a 4096-character limit.
            if (JsonSerializer.Serialize(evidenceList, EvidenceJsonOptions).Length > 4096)
            {
                return Invalid("evidence_too_long");
            }

            var suggestion = new AgentSuggestion(action!, reason.Trim(), evidenceList, confidence);
            return new SuggestionValidationResult(true, suggestion, null);
        }
    }

    private static SuggestionValidationResult Invalid(string reason) =>
        new(false, null, reason);
}
