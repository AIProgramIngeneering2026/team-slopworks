namespace TeamSlopworks.Application.Storage;

public interface IJobRepository
{
    Task<CreateJobStorageResult> CreateOrGetIdempotentAsync(
        Guid newJobId,
        string idempotencyKey,
        string requestHash,
        string language,
        string filePath,
        CancellationToken cancellationToken,
        string? creationCorrelationId = null);

    Task<JobRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically claims the earliest job in <see cref="TeamSlopworks.Domain.JobStatus.Created"/> state
    /// by updating its persisted status to <see cref="TeamSlopworks.Domain.JobStatus.Running"/> and
    /// appending a status history record within a single transaction so no two workers can claim the same job.
    /// <para>
    /// Invariant: the returned <see cref="JobRecord.Job"/> is intentionally in
    /// <see cref="TeamSlopworks.Domain.JobStatus.Created"/> state because
    /// <see cref="TeamSlopworks.Application.Processing.Dispatcher.RunAsync"/> calls <c>job.Start()</c> itself.
    /// Returning a <see cref="TeamSlopworks.Domain.Job"/> already in <c>Running</c> would cause
    /// <see cref="TeamSlopworks.Domain.InvalidJobTransitionException"/>.
    /// </para>
    /// </summary>
    Task<JobRecord?> TryClaimNextCreatedJobAsync(CancellationToken cancellationToken);

    Task SaveJobOutcomeAsync(JobRecord record, CancellationToken cancellationToken);

    Task<int> RecoverInterruptedJobsAsync(CancellationToken cancellationToken);
}
