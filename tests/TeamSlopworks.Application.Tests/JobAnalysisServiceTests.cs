using TeamSlopworks.Application.Analysis;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Tests;

public sealed class JobAnalysisServiceTests
{
    [Fact]
    public async Task ConcurrentScopes_InvokeAdvisorOnceAndReturnSamePendingSuggestion()
    {
        var jobs = new InMemoryJobRepository();
        var jobId = Guid.NewGuid();
        await jobs.CreateOrGetIdempotentAsync(jobId, "secret-key", "secret-hash", "ru", "/secret/file.pdf", CancellationToken.None);
        var claimed = (await jobs.TryClaimNextCreatedJobAsync(CancellationToken.None))!;
        claimed.Job.Start();
        claimed.Job.Complete(new JobResult("secret PDF text", 3, 15));
        await jobs.SaveJobOutcomeAsync(claimed, CancellationToken.None);

        var responder = new BlockingResponder();
        var registry = new ToolRegistry();
        registry.Register(new MockJobAdvisorTool(responder));
        var suggestions = new SingleSuggestionStore();
        var firstService = new JobAnalysisService(jobs, suggestions, registry, new SuggestionResponseValidator());
        var secondService = new JobAnalysisService(jobs, suggestions, registry, new SuggestionResponseValidator());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var first = firstService.RequestAnalysisAsync(jobId, "first", deadline.Token);
        var input = await responder.Entered.Task.WaitAsync(deadline.Token);
        var second = secondService.RequestAnalysisAsync(jobId, "second", deadline.Token);
        using var cancelled = new CancellationTokenSource();
        var abandoned = secondService.RequestAnalysisAsync(jobId, "abandoned", cancelled.Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        responder.Release.SetResult();

        var created = await first;
        var replay = await second;
        Assert.Equal(1, responder.Calls);
        Assert.Equal(new JobAnalysisToolInput(jobId, 1, "done", "ru", 3, 15, null), input);
        Assert.Equal(RequestAnalysisStatus.Created, created.Status);
        Assert.Equal(RequestAnalysisStatus.Existing, replay.Status);
        Assert.Equal(created.Record, replay.Record);
        var record = Assert.IsType<JobSuggestionRecord>(created.Record);
        Assert.Equal(1, record.Suggestion.Confidence);
        Assert.Null(record.Decision);
        Assert.Equal(JobStatus.Done, claimed.Job.Status);
    }

    private sealed class BlockingResponder : IJobAdvisorResponder
    {
        public readonly TaskCompletionSource<JobAnalysisToolInput> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        public async Task<ToolResult<string>> RespondAsync(JobAnalysisToolInput input, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult(input);
            await Release.Task.WaitAsync(cancellationToken);
            return new ToolResult<string>.Success(
                """{"action":"accept_result","reason":"OCR succeeded","evidence":[{"field":"status","value":"done"}],"confidence":1}""");
        }
    }

    private sealed class SingleSuggestionStore : IJobSuggestionRepository
    {
        private JobSuggestionRecord? _record;

        public Task<JobSuggestionRecord?> GetByJobIdAsync(Guid jobId, int attemptNumber, CancellationToken cancellationToken) =>
            Task.FromResult(_record);

        public Task<(JobSuggestionRecord Record, bool Created)> SaveOrGetSuggestionAsync(
            JobSuggestionRecord candidate, CancellationToken cancellationToken)
        {
            var existing = Interlocked.CompareExchange(ref _record, candidate, null);
            return Task.FromResult((existing ?? candidate, existing is null));
        }

        public Task<RecordDecisionStorageResult> RecordDecisionAsync(
            Guid jobId, Guid suggestionId, string choice, string comment, string? correlationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
