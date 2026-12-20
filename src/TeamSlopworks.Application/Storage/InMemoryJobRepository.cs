using TeamSlopworks.Application.Processing;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Storage;

public sealed class InMemoryJobRepository : IJobRepository
{
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, StoredJob> _jobs = [];
    private readonly Dictionary<string, IdempotencyEntry> _idempotencyRecords = new(StringComparer.Ordinal);
    private readonly List<StatusHistoryEntry> _statusHistory = [];

    public Task<CreateJobStorageResult> CreateOrGetIdempotentAsync(
        Guid newJobId,
        string idempotencyKey,
        string requestHash,
        string language,
        string filePath,
        CancellationToken cancellationToken,
        string? creationCorrelationId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        lock (_sync)
        {
            if (_idempotencyRecords.TryGetValue(idempotencyKey, out var existing))
            {
                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    return Task.FromResult(new CreateJobStorageResult(CreateJobStorageStatus.IdempotencyConflict, null));
                }

                var existingJob = _jobs[existing.JobId];
                return Task.FromResult(new CreateJobStorageResult(
                    CreateJobStorageStatus.ExistingMatched,
                    ToJobRecord(existingJob, Job.Rehydrate(existingJob.State))));
            }

            var now = DateTimeOffset.UtcNow;
            var stored = new StoredJob(
                newJobId,
                new JobState(JobStatus.Created),
                language,
                filePath,
                idempotencyKey,
                requestHash,
                now,
                now,
                creationCorrelationId);

            _jobs[newJobId] = stored;
            _idempotencyRecords[idempotencyKey] = new IdempotencyEntry(idempotencyKey, requestHash, newJobId, now);
            _statusHistory.Add(new StatusHistoryEntry(newJobId, null, JobStatus.Created, null, now));

            return Task.FromResult(new CreateJobStorageResult(
                CreateJobStorageStatus.Created,
                ToJobRecord(stored, Job.Rehydrate(stored.State))));
        }
    }

    public Task<JobRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            return Task.FromResult(_jobs.TryGetValue(id, out var stored)
                ? ToJobRecord(stored, Job.Rehydrate(stored.State))
                : null);
        }
    }

    public Task<JobRecord?> TryClaimNextCreatedJobAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            var next = _jobs.Values
                .Where(job => job.State.Status == JobStatus.Created)
                .OrderBy(job => job.CreatedAtUtc)
                .ThenBy(job => job.Id)
                .FirstOrDefault();

            if (next is null)
            {
                return Task.FromResult<JobRecord?>(null);
            }

            var now = DateTimeOffset.UtcNow;
            next.State = new JobState(JobStatus.Running);
            next.UpdatedAtUtc = now;
            _statusHistory.Add(new StatusHistoryEntry(next.Id, JobStatus.Created, JobStatus.Running, null, now));

            // Keep the returned domain Job in Created so Dispatcher.RunAsync can call job.Start().
            return Task.FromResult<JobRecord?>(ToJobRecord(next, new Job()));
        }
    }

    public Task SaveJobOutcomeAsync(JobRecord record, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(record.Job);

        var state = record.Job.State;
        if (state.Status is not (JobStatus.Done or JobStatus.Failed))
        {
            throw new InvalidOperationException(
                $"Job outcome must be in terminal state Done or Failed, but was {state.Status}.");
        }

        lock (_sync)
        {
            if (!_jobs.TryGetValue(record.Id, out var stored))
            {
                throw new InvalidOperationException($"Job '{record.Id}' was not found.");
            }

            if (stored.State.Status != JobStatus.Running)
            {
                throw new InvalidJobTransitionException(stored.State.Status, state.Status);
            }

            var previousStatus = stored.State.Status;
            var now = DateTimeOffset.UtcNow;
            stored.State = state;
            stored.UpdatedAtUtc = now;
            _statusHistory.Add(new StatusHistoryEntry(
                stored.Id,
                previousStatus,
                state.Status,
                state.Status == JobStatus.Failed ? state.Failure?.Code ?? state.ErrorReason : null,
                now));
        }

        return Task.CompletedTask;
    }

    public Task<int> RecoverInterruptedJobsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            var runningEntries = _jobs.Values
                .Where(job => job.State.Status == JobStatus.Running)
                .ToList();

            if (runningEntries.Count == 0)
            {
                return Task.FromResult(0);
            }

            var rehydrated = runningEntries
                .Select(entry => (Entry: entry, DomainJob: Job.Rehydrate(new JobState(JobStatus.Running))))
                .ToList();

            Dispatcher.RecoverInterruptedJobs(rehydrated.Select(item => item.DomainJob));

            var now = DateTimeOffset.UtcNow;
            foreach (var (entry, domainJob) in rehydrated)
            {
                entry.State = domainJob.State;
                entry.UpdatedAtUtc = now;
                _statusHistory.Add(new StatusHistoryEntry(
                    entry.Id,
                    JobStatus.Running,
                    domainJob.Status,
                    domainJob.Failure?.Code,
                    now));
            }

            return Task.FromResult(rehydrated.Count);
        }
    }

    private static JobRecord ToJobRecord(StoredJob stored, Job job) =>
        new(
            stored.Id,
            job,
            stored.Language,
            stored.FilePath,
            stored.IdempotencyKey,
            stored.RequestHash,
            stored.CreatedAtUtc,
            stored.UpdatedAtUtc,
            stored.CreationCorrelationId);

    private sealed class StoredJob(
        Guid id,
        JobState state,
        string language,
        string filePath,
        string? idempotencyKey,
        string requestHash,
        DateTimeOffset createdAtUtc,
        DateTimeOffset updatedAtUtc,
        string? creationCorrelationId)
    {
        public Guid Id { get; } = id;
        public JobState State { get; set; } = state;
        public string Language { get; } = language;
        public string FilePath { get; } = filePath;
        public string? IdempotencyKey { get; } = idempotencyKey;
        public string RequestHash { get; } = requestHash;
        public DateTimeOffset CreatedAtUtc { get; } = createdAtUtc;
        public DateTimeOffset UpdatedAtUtc { get; set; } = updatedAtUtc;
        public string? CreationCorrelationId { get; } = creationCorrelationId;
    }

    private sealed record IdempotencyEntry(
        string Key,
        string RequestHash,
        Guid JobId,
        DateTimeOffset CreatedAtUtc);

    private sealed record StatusHistoryEntry(
        Guid JobId,
        JobStatus? FromStatus,
        JobStatus ToStatus,
        string? Note,
        DateTimeOffset ChangedAtUtc);
}
