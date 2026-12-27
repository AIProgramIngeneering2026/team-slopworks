using TeamSlopworks.Domain;

namespace TeamSlopworks.Domain.Tests;

public sealed class JobSuggestionTests
{
    [Theory]
    [InlineData(SuggestionActions.AcceptResult)]
    [InlineData(SuggestionActions.ManualQualityCheck)]
    [InlineData(SuggestionActions.CheckOcrProvider)]
    [InlineData(SuggestionActions.RequestBetterPdf)]
    [InlineData(SuggestionActions.EscalatePipelineError)]
    public void SuggestionActions_AllowsAllClosedActions(string action)
    {
        Assert.True(SuggestionActions.IsAllowed(action));
        Assert.Contains(action, SuggestionActions.Allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("auto_approve")]
    [InlineData("restart_job")]
    [InlineData("ACCEPT_RESULT")]
    public void SuggestionActions_RejectsUnknownActions(string? action)
    {
        Assert.False(SuggestionActions.IsAllowed(action));
    }

    [Theory]
    [InlineData(OperatorDecisionChoices.Accept, true)]
    [InlineData(OperatorDecisionChoices.Reject, true)]
    [InlineData("approve", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OperatorDecisionChoices_ValidatesClosedChoices(string? choice, bool expected)
    {
        Assert.Equal(expected, OperatorDecisionChoices.IsAllowed(choice));
    }

    [Fact]
    public void SuggestionAndDecisionRecords_PreserveValuesSeparately()
    {
        var jobId = Guid.NewGuid();
        var suggestionId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;
        var decidedAt = createdAt.AddMinutes(1);

        var suggestion = new AgentSuggestion(
            SuggestionActions.CheckOcrProvider,
            "OCR timed out",
            [new SuggestionEvidence("error_code", "ocr_timeout")],
            0.85);
        var decision = new OperatorDecision(
            suggestionId,
            jobId,
            OperatorDecisionChoices.Accept,
            "Checking OCR logs",
            decidedAt,
            "corr-decision");
        var record = new JobSuggestionRecord(
            suggestionId,
            jobId,
            1,
            suggestion,
            createdAt,
            "corr-analysis",
            decision);

        Assert.Equal(suggestionId, record.Id);
        Assert.Equal(jobId, record.JobId);
        Assert.Equal(1, record.AttemptNumber);
        Assert.Equal(suggestion, record.Suggestion);
        Assert.Equal(decision, record.Decision);
        Assert.Equal("corr-analysis", record.CorrelationId);
        Assert.Equal("corr-decision", record.Decision?.CorrelationId);
    }
}
