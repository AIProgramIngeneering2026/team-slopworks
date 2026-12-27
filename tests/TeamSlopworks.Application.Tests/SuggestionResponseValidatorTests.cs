using System.Text.Json;
using TeamSlopworks.Application.Analysis;

namespace TeamSlopworks.Application.Tests;

public sealed class SuggestionResponseValidatorTests
{
    private static readonly JobAnalysisToolInput Input = new(Guid.NewGuid(), 1, "done", "ru", 5, 30, null);
    private const string ValidEvidence = """[{"field":"word_count","value":"5"}]""";
    private readonly SuggestionResponseValidator _validator = new();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Validate_AcceptsConfidenceBounds(double confidence)
    {
        var result = _validator.Validate(Response(confidence: JsonSerializer.Serialize(confidence)), Input);

        Assert.True(result.IsValid);
        Assert.Equal(confidence, result.Suggestion?.Confidence);
    }

    [Theory]
    [InlineData("operator_decision")]
    [InlineData("job_status")]
    [InlineData("autoApprove")]
    public void Validate_RejectsExtraRootFields(string field)
    {
        var json = Response()[..^1] + $$""","{{field}}":true}""";

        Assert.False(_validator.Validate(json, Input).IsValid);
    }

    [Theory]
    [InlineData("\"0.9\"")]
    [InlineData("1e999")]
    public void Validate_RejectsNonNumericOrNonFiniteConfidence(string confidence) =>
        Assert.False(_validator.Validate(Response(confidence: confidence), Input).IsValid);

    [Theory]
    [InlineData("""[{"field":"word_count","value":"05"}]""")]
    [InlineData("""[{"field":"word_count","value":5}]""")]
    [InlineData("""[{"field":"word_count","value":"5","extra":false}]""")]
    [InlineData("""[{"field":"word_count","value":"5","value":"5"}]""")]
    public void Validate_RejectsEvidenceOutsideExactSchema(string evidence) =>
        Assert.False(_validator.Validate(Response(evidence: evidence), Input).IsValid);

    [Fact]
    public void Validate_RejectsOversizedAndMalformedReasons()
    {
        Assert.True(_validator.Validate(Response(reason: new string('x', 1000)), Input).IsValid);
        Assert.False(_validator.Validate(Response(reason: new string('x', 1001)), Input).IsValid);
        Assert.False(_validator.Validate(Response().Replace("\"ok\"", "\"\\uD800\"", StringComparison.Ordinal), Input).IsValid);
    }

    [Fact]
    public void Validate_RejectsEvidenceThatCannotFitInStorage()
    {
        var evidence = "[" + string.Join(",", Enumerable.Repeat(ValidEvidence[1..^1], 200)) + "]";

        Assert.False(_validator.Validate(Response(evidence: evidence), Input).IsValid);
    }

    private static string Response(string reason = "ok", string evidence = ValidEvidence, string confidence = "0.9") =>
        $$"""{"action":"accept_result","reason":{{JsonSerializer.Serialize(reason)}},"evidence":{{evidence}},"confidence":{{confidence}}}""";
}
