using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Analysis;

public sealed class JobAnalysisService(
    IJobRepository jobRepository,
    IJobSuggestionRepository suggestionRepository,
    IToolRegistry toolRegistry,
    ISuggestionResponseValidator responseValidator,
    IJobEventLogger? jobEventLogger = null) : IJobAnalysisService
{
    public const int MaxCommentLength = 1000;

    private static readonly Lock AnalysisGatesLock = new();
    private static readonly Dictionary<Guid, AnalysisGate> AnalysisGates = [];

    private readonly IJobRepository _jobRepository =
        jobRepository ?? throw new ArgumentNullException(nameof(jobRepository));
    private readonly IJobSuggestionRepository _suggestionRepository =
        suggestionRepository ?? throw new ArgumentNullException(nameof(suggestionRepository));
    private readonly ToolInvoker _toolInvoker =
        new(toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry)));
    private readonly ISuggestionResponseValidator _responseValidator =
        responseValidator ?? throw new ArgumentNullException(nameof(responseValidator));
    private readonly IJobEventLogger? _jobEventLogger = jobEventLogger;

    public async Task<RequestAnalysisResult> RequestAnalysisAsync(
        Guid jobId,
        string correlationId,
        CancellationToken ct)
    {
        AnalysisGate gate;
        lock (AnalysisGatesLock)
        {
            if (!AnalysisGates.TryGetValue(jobId, out gate!))
            {
                gate = new AnalysisGate();
                AnalysisGates.Add(jobId, gate);
            }

            gate.Users++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(ct);
            try
            {
                return await AnalyzeAsync(jobId, correlationId, ct);
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            lock (AnalysisGatesLock)
            {
                if (--gate.Users == 0)
                {
                    AnalysisGates.Remove(jobId);
                    gate.Semaphore.Dispose();
                }
            }
        }
    }

    private async Task<RequestAnalysisResult> AnalyzeAsync(
        Guid jobId,
        string correlationId,
        CancellationToken ct)
    {
        var job = await _jobRepository.GetByIdAsync(jobId, ct);
        if (job is null)
        {
            _jobEventLogger?.LogJobAnalysis(jobId, null, correlationId, "rejected", "job_not_found");
            return new RequestAnalysisResult(RequestAnalysisStatus.JobNotFound);
        }

        var state = job.Job.State;
        if (state.Status is not (JobStatus.Done or JobStatus.Failed))
        {
            _jobEventLogger?.LogJobAnalysis(
                jobId,
                null,
                correlationId,
                "rejected",
                "job_not_completed",
                $"job_status:{state.Status.ToString().ToLowerInvariant()}");
            return new RequestAnalysisResult(RequestAnalysisStatus.JobNotCompleted);
        }

        var existing = await _suggestionRepository.GetByJobIdAsync(
            jobId,
            JobAnalysisContextBuilder.DefaultAttemptNumber,
            ct);
        if (existing is not null)
        {
            _jobEventLogger?.LogJobAnalysis(jobId, existing.Id, correlationId, "existing");
            return new RequestAnalysisResult(RequestAnalysisStatus.Existing, existing);
        }

        var input = JobAnalysisContextBuilder.Build(job);
        var toolResult = await _toolInvoker.InvokeAsync<JobAnalysisToolInput, string>(
            MockJobAdvisorTool.ToolName,
            input,
            ct);

        if (toolResult is ToolResult<string>.Failure failure)
        {
            if (string.Equals(failure.Error.Code, "agent_timeout", StringComparison.Ordinal))
            {
                _jobEventLogger?.LogJobAnalysis(
                    jobId,
                    null,
                    correlationId,
                    "rejected",
                    "agent_timeout",
                    "tool_timeout");
                return new RequestAnalysisResult(
                    RequestAnalysisStatus.AgentTimeout,
                    FailureReason: failure.Error.Code);
            }

            _jobEventLogger?.LogJobAnalysis(
                jobId,
                null,
                correlationId,
                "rejected",
                "agent_invalid_response",
                "tool_failure");
            return new RequestAnalysisResult(
                RequestAnalysisStatus.AgentInvalidResponse,
                FailureReason: "tool_failure");
        }

        var rawJson = ((ToolResult<string>.Success)toolResult).Value;
        var validation = _responseValidator.Validate(rawJson, input);
        if (!validation.IsValid || validation.Suggestion is null)
        {
            _jobEventLogger?.LogJobAnalysis(
                jobId,
                null,
                correlationId,
                "rejected",
                "agent_invalid_response",
                "schema_validation_failed");
            return new RequestAnalysisResult(
                RequestAnalysisStatus.AgentInvalidResponse,
                FailureReason: validation.FailureReason);
        }

        var candidate = new JobSuggestionRecord(
            Guid.NewGuid(),
            jobId,
            JobAnalysisContextBuilder.DefaultAttemptNumber,
            validation.Suggestion,
            DateTimeOffset.UtcNow,
            correlationId);

        var (saved, created) = await _suggestionRepository.SaveOrGetSuggestionAsync(candidate, ct);
        _jobEventLogger?.LogJobAnalysis(
            jobId,
            saved.Id,
            correlationId,
            created ? "created" : "existing");

        return new RequestAnalysisResult(
            created ? RequestAnalysisStatus.Created : RequestAnalysisStatus.Existing,
            saved);
    }

    public async Task<GetAnalysisResult> GetAnalysisAsync(Guid jobId, CancellationToken ct)
    {
        var job = await _jobRepository.GetByIdAsync(jobId, ct);
        if (job is null)
        {
            return new GetAnalysisResult(GetAnalysisStatus.JobNotFound);
        }

        var suggestion = await _suggestionRepository.GetByJobIdAsync(
            jobId,
            JobAnalysisContextBuilder.DefaultAttemptNumber,
            ct);
        if (suggestion is null)
        {
            return new GetAnalysisResult(GetAnalysisStatus.SuggestionNotFound);
        }

        return new GetAnalysisResult(GetAnalysisStatus.Found, suggestion);
    }

    public async Task<SubmitDecisionResult> SubmitDecisionAsync(
        Guid jobId,
        Guid suggestionId,
        string choice,
        string comment,
        string correlationId,
        CancellationToken ct)
    {
        if (!OperatorDecisionChoices.IsAllowed(choice))
        {
            _jobEventLogger?.LogOperatorDecision(
                jobId,
                suggestionId,
                correlationId,
                choice ?? string.Empty,
                "rejected",
                "invalid_parameters");
            return new SubmitDecisionResult(
                SubmitDecisionStatus.InvalidParameters,
                ValidationField: "choice",
                ValidationMessage: "Допустимые значения choice: accept или reject.");
        }

        var trimmedComment = comment?.Trim() ?? string.Empty;
        if (trimmedComment.Length == 0 || trimmedComment.Length > MaxCommentLength || trimmedComment.Contains('\0'))
        {
            _jobEventLogger?.LogOperatorDecision(
                jobId,
                suggestionId,
                correlationId,
                choice,
                "rejected",
                "invalid_parameters");
            return new SubmitDecisionResult(
                SubmitDecisionStatus.InvalidParameters,
                ValidationField: "comment",
                ValidationMessage: $"Комментарий оператора должен содержать от 1 до {MaxCommentLength} символов без нулевых символов.");
        }

        var job = await _jobRepository.GetByIdAsync(jobId, ct);
        if (job is null)
        {
            _jobEventLogger?.LogOperatorDecision(
                jobId,
                suggestionId,
                correlationId,
                choice,
                "rejected",
                "job_not_found");
            return new SubmitDecisionResult(SubmitDecisionStatus.JobNotFound);
        }

        var storageResult = await _suggestionRepository.RecordDecisionAsync(
            jobId,
            suggestionId,
            choice,
            trimmedComment,
            correlationId,
            ct);

        switch (storageResult.Status)
        {
            case RecordDecisionStorageStatus.Saved:
                _jobEventLogger?.LogOperatorDecision(jobId, suggestionId, correlationId, choice, "saved");
                return new SubmitDecisionResult(SubmitDecisionStatus.Saved, storageResult.Suggestion);
            case RecordDecisionStorageStatus.IdempotentReplay:
                _jobEventLogger?.LogOperatorDecision(jobId, suggestionId, correlationId, choice, "idempotent_replay");
                return new SubmitDecisionResult(SubmitDecisionStatus.IdempotentReplay, storageResult.Suggestion);
            case RecordDecisionStorageStatus.Conflict:
                _jobEventLogger?.LogOperatorDecision(
                    jobId,
                    suggestionId,
                    correlationId,
                    choice,
                    "conflict",
                    "decision_conflict");
                return new SubmitDecisionResult(SubmitDecisionStatus.Conflict);
            default:
                _jobEventLogger?.LogOperatorDecision(
                    jobId,
                    suggestionId,
                    correlationId,
                    choice,
                    "rejected",
                    "suggestion_not_found");
                return new SubmitDecisionResult(SubmitDecisionStatus.SuggestionNotFound);
        }
    }

    private sealed class AnalysisGate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }
}
