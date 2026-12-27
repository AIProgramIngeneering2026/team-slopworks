using TeamSlopworks.Application.Analysis;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Tests;

public sealed class JobAnalysisContractTests
{
    [Fact]
    public void ContextBuilder_DoneJob_IncludesOnlyAllowlistedFields()
    {
        var job = new Job();
        job.Start();
        job.Complete(new JobResult("TOP SECRET PDF TEXT Authorization: Bearer sk-123", 7, 45));
        var record = new JobRecord(
            Guid.NewGuid(),
            job,
            "ru",
            "/secret/path/file.pdf",
            "idem-key-secret",
            "hash-secret",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        var input = JobAnalysisContextBuilder.Build(record);
        var facts = input.ToAllowedFacts();

        Assert.Equal(record.Id, input.JobId);
        Assert.Equal(1, input.AttemptNumber);
        Assert.Equal("done", input.Status);
        Assert.Equal("ru", input.Language);
        Assert.Equal(7, input.WordCount);
        Assert.Equal(45, input.CharacterCount);
        Assert.Null(input.ErrorCode);

        Assert.Equal(6, facts.Count);
        Assert.Equal("done", facts["status"]);
        Assert.Equal("7", facts["word_count"]);
        Assert.Equal("45", facts["character_count"]);
        Assert.False(facts.ContainsKey("error_code"));
        Assert.DoesNotContain(facts.Values, value => value.Contains("TOP SECRET", StringComparison.Ordinal));
    }

    [Fact]
    public void ContextBuilder_FailedJob_IncludesErrorCodeAndOmitsFailureDetail()
    {
        var job = new Job();
        job.Start();
        job.Fail(new JobFailure("ocr_timeout", "Internal secret stack trace token=abc"));
        var record = new JobRecord(
            Guid.NewGuid(),
            job,
            "en",
            "/secret/file.pdf",
            "idem-key",
            "hash",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        var input = JobAnalysisContextBuilder.Build(record);
        var facts = input.ToAllowedFacts();

        Assert.Equal("failed", input.Status);
        Assert.Equal("ocr_timeout", input.ErrorCode);
        Assert.Null(input.WordCount);
        Assert.Null(input.CharacterCount);
        Assert.Equal("ocr_timeout", facts["error_code"]);
        Assert.DoesNotContain(facts.Values, value => value.Contains("token=abc", StringComparison.Ordinal));
    }

    [Fact]
    public void ContextBuilder_RunningJob_Throws()
    {
        var job = new Job();
        job.Start();
        var record = new JobRecord(
            Guid.NewGuid(),
            job,
            "ru",
            "a.pdf",
            "k",
            "h",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        Assert.Throws<InvalidOperationException>(() => JobAnalysisContextBuilder.Build(record));
    }

    [Theory]
    [InlineData("done", 12L, 80L, null, SuggestionActions.AcceptResult)]
    [InlineData("done", 0L, 0L, null, SuggestionActions.ManualQualityCheck)]
    [InlineData("failed", null, null, "ocr_timeout", SuggestionActions.CheckOcrProvider)]
    [InlineData("failed", null, null, "ocr_unavailable", SuggestionActions.CheckOcrProvider)]
    [InlineData("failed", null, null, "unreadable_document", SuggestionActions.RequestBetterPdf)]
    [InlineData("failed", null, null, "ocr_invalid_response", SuggestionActions.EscalatePipelineError)]
    public async Task DefaultMockResponderAndValidator_HandleAllClosedActions(
        string status,
        long? wordCount,
        long? charCount,
        string? errorCode,
        string expectedAction)
    {
        var input = new JobAnalysisToolInput(
            Guid.NewGuid(),
            1,
            status,
            "ru",
            wordCount,
            charCount,
            errorCode);
        var tool = new MockJobAdvisorTool(new DefaultMockJobAdvisorResponder());
        var validator = new SuggestionResponseValidator();

        var toolResult = await tool.ExecuteAsync(input, CancellationToken.None);

        var success = Assert.IsType<ToolResult<string>.Success>(toolResult);
        var validation = validator.Validate(success.Value, input);
        Assert.True(validation.IsValid);
        Assert.NotNull(validation.Suggestion);
        Assert.Equal(expectedAction, validation.Suggestion.Action);
    }

    [Fact]
    public async Task MockJobAdvisorTool_NullInput_ReturnsInvalidParameters()
    {
        var tool = new MockJobAdvisorTool(new DefaultMockJobAdvisorResponder());

        var result = await tool.ExecuteAsync(null!, CancellationToken.None);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("invalid_parameters", failure.Error.Code);
    }

    [Theory]
    [InlineData("", "empty_response")]
    [InlineData("{not-json", "invalid_json")]
    [InlineData("[]", "root_not_object")]
    [InlineData("""{"action":"accept_result","reason":"ok","evidence":[{"field":"status","value":"done"}],"confidence":0.9,"decision":"accept"}""", "unexpected_property:decision")]
    [InlineData("""{"action":"accept_result","reason":"ok","evidence":[{"field":"status","value":"done"}],"confidence":0.9,"auto_approve":true}""", "unexpected_property:auto_approve")]
    [InlineData("""{"action":"restart_job","reason":"ok","evidence":[{"field":"status","value":"done"}],"confidence":0.9}""", "disallowed_action:restart_job")]
    [InlineData("""{"action":"accept_result","reason":"   ","evidence":[{"field":"status","value":"done"}],"confidence":0.9}""", "empty_reason")]
    [InlineData("""{"action":"accept_result","reason":"ok","evidence":[{"field":"status","value":"done"}],"confidence":1.2}""", "invalid_confidence")]
    [InlineData("""{"action":"accept_result","reason":"ok","evidence":[{"field":"status","value":"done"}],"confidence":-0.1}""", "invalid_confidence")]
    [InlineData("""{"action":"accept_result","reason":"ok","evidence":[],"confidence":0.9}""", "empty_evidence")]
    [InlineData("""{"action":"accept_result","reason":"ok","evidence":[{"field":"status","value":"failed"}],"confidence":0.9}""", "evidence_mismatch:status")]
    [InlineData("""{"action":"accept_result","reason":"ok","evidence":[{"field":"invented","value":"1"}],"confidence":0.9}""", "evidence_mismatch:invented")]
    public void Validator_RejectsInvalidResponses(string json, string expectedFailureReason)
    {
        var input = new JobAnalysisToolInput(Guid.NewGuid(), 1, "done", "ru", 5, 30, null);
        var validator = new SuggestionResponseValidator();

        var result = validator.Validate(json, input);

        Assert.False(result.IsValid);
        Assert.Null(result.Suggestion);
        Assert.Equal(expectedFailureReason, result.FailureReason);
    }

    [Fact]
    public async Task JobAnalysisService_FullLifecycleAndErrorMapping()
    {
        var jobRepo = new InMemoryJobRepository();
        var suggestionRepo = new InMemorySuggestionRepository();
        var registry = new ToolRegistry();
        var stubResponder = new StubResponder();
        registry.Register(new MockJobAdvisorTool(stubResponder));
        var service = new JobAnalysisService(
            jobRepo,
            suggestionRepo,
            registry,
            new SuggestionResponseValidator());

        var unknownId = Guid.NewGuid();
        Assert.Equal(
            RequestAnalysisStatus.JobNotFound,
            (await service.RequestAnalysisAsync(unknownId, "corr-1", CancellationToken.None)).Status);
        Assert.Equal(
            GetAnalysisStatus.JobNotFound,
            (await service.GetAnalysisAsync(unknownId, CancellationToken.None)).Status);

        var jobId = Guid.NewGuid();
        await jobRepo.CreateOrGetIdempotentAsync(jobId, "k1", "h1", "ru", "a.pdf", CancellationToken.None);
        Assert.Equal(
            RequestAnalysisStatus.JobNotCompleted,
            (await service.RequestAnalysisAsync(jobId, "corr-2", CancellationToken.None)).Status);
        Assert.Equal(0, stubResponder.Calls);

        var claimed = await jobRepo.TryClaimNextCreatedJobAsync(CancellationToken.None);
        claimed!.Job.Start();
        claimed.Job.Fail(new JobFailure("ocr_timeout", "timed out"));
        await jobRepo.SaveJobOutcomeAsync(claimed, CancellationToken.None);

        Assert.Equal(
            GetAnalysisStatus.SuggestionNotFound,
            (await service.GetAnalysisAsync(jobId, CancellationToken.None)).Status);

        // Timeout
        stubResponder.NextResult = new ToolResult<string>.Failure(new ToolError("agent_timeout", "timeout"));
        Assert.Equal(
            RequestAnalysisStatus.AgentTimeout,
            (await service.RequestAnalysisAsync(jobId, "corr-3", CancellationToken.None)).Status);

        // Validation failure
        stubResponder.NextResult = new ToolResult<string>.Success(
            """{"action":"check_ocr_provider","reason":"x","evidence":[{"field":"error_code","value":"ocr_timeout"}],"confidence":1.5}""");
        Assert.Equal(
            RequestAnalysisStatus.AgentInvalidResponse,
            (await service.RequestAnalysisAsync(jobId, "corr-4", CancellationToken.None)).Status);

        // Recovery with valid response
        stubResponder.NextResult = null;
        var created = await service.RequestAnalysisAsync(jobId, "corr-5", CancellationToken.None);
        Assert.Equal(RequestAnalysisStatus.Created, created.Status);
        Assert.NotNull(created.Record);

        // Existing replay
        var existing = await service.RequestAnalysisAsync(jobId, "corr-6", CancellationToken.None);
        Assert.Equal(RequestAnalysisStatus.Existing, existing.Status);
        Assert.Equal(created.Record.Id, existing.Record!.Id);

        // Invalid decision params
        var badChoice = await service.SubmitDecisionAsync(jobId, created.Record.Id, "yes", "ok", "corr-7", CancellationToken.None);
        Assert.Equal(SubmitDecisionStatus.InvalidParameters, badChoice.Status);
        var badComment = await service.SubmitDecisionAsync(jobId, created.Record.Id, "accept", "   ", "corr-8", CancellationToken.None);
        Assert.Equal(SubmitDecisionStatus.InvalidParameters, badComment.Status);

        // Valid decision + idempotent replay + conflict
        var saved = await service.SubmitDecisionAsync(jobId, created.Record.Id, "accept", "Check provider logs", "corr-9", CancellationToken.None);
        Assert.Equal(SubmitDecisionStatus.Saved, saved.Status);

        var replay = await service.SubmitDecisionAsync(jobId, created.Record.Id, "accept", "Check provider logs", "corr-10", CancellationToken.None);
        Assert.Equal(SubmitDecisionStatus.IdempotentReplay, replay.Status);
        Assert.Equal(saved.Record!.Decision!.DecidedAtUtc, replay.Record!.Decision!.DecidedAtUtc);

        var conflict = await service.SubmitDecisionAsync(jobId, created.Record.Id, "reject", "No", "corr-11", CancellationToken.None);
        Assert.Equal(SubmitDecisionStatus.Conflict, conflict.Status);

        var fetched = await service.GetAnalysisAsync(jobId, CancellationToken.None);
        Assert.Equal(GetAnalysisStatus.Found, fetched.Status);
        Assert.Equal("accept", fetched.Record!.Decision!.Choice);
    }

    private sealed class StubResponder : IJobAdvisorResponder
    {
        private readonly DefaultMockJobAdvisorResponder _default = new();
        public int Calls { get; private set; }
        public ToolResult<string>? NextResult { get; set; }

        public Task<ToolResult<string>> RespondAsync(JobAnalysisToolInput input, CancellationToken cancellationToken)
        {
            Calls++;
            return NextResult is not null
                ? Task.FromResult(NextResult)
                : _default.RespondAsync(input, cancellationToken);
        }
    }

    private sealed class InMemorySuggestionRepository : IJobSuggestionRepository
    {
        private readonly Dictionary<(Guid JobId, int Attempt), JobSuggestionRecord> _store = [];

        public Task<JobSuggestionRecord?> GetByJobIdAsync(Guid jobId, int attemptNumber, CancellationToken cancellationToken) =>
            Task.FromResult(_store.TryGetValue((jobId, attemptNumber), out var value) ? value : null);

        public Task<(JobSuggestionRecord Record, bool Created)> SaveOrGetSuggestionAsync(
            JobSuggestionRecord candidate,
            CancellationToken cancellationToken)
        {
            var key = (candidate.JobId, candidate.AttemptNumber);
            if (_store.TryGetValue(key, out var existing))
            {
                return Task.FromResult((existing, false));
            }

            _store[key] = candidate;
            return Task.FromResult((candidate, true));
        }

        public Task<RecordDecisionStorageResult> RecordDecisionAsync(
            Guid jobId,
            Guid suggestionId,
            string choice,
            string comment,
            string? correlationId,
            CancellationToken cancellationToken)
        {
            var key = (jobId, 1);
            if (!_store.TryGetValue(key, out var record) || record.Id != suggestionId)
            {
                return Task.FromResult(new RecordDecisionStorageResult(RecordDecisionStorageStatus.NotFound, null));
            }

            if (record.Decision is not null)
            {
                var same = record.Decision.Choice == choice && record.Decision.Comment == comment;
                return Task.FromResult(new RecordDecisionStorageResult(
                    same ? RecordDecisionStorageStatus.IdempotentReplay : RecordDecisionStorageStatus.Conflict,
                    record));
            }

            var updated = record with
            {
                Decision = new OperatorDecision(suggestionId, jobId, choice, comment, DateTimeOffset.UtcNow, correlationId)
            };
            _store[key] = updated;
            return Task.FromResult(new RecordDecisionStorageResult(RecordDecisionStorageStatus.Saved, updated));
        }
    }
}
