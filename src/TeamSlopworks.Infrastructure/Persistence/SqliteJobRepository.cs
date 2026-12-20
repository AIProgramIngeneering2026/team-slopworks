using Microsoft.EntityFrameworkCore;
using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Persistence.Entities;

namespace TeamSlopworks.Infrastructure.Persistence;

public sealed class SqliteJobRepository(AppDbContext dbContext) : IJobRepository
{
    private readonly AppDbContext _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));

    public async Task<CreateJobStorageResult> CreateOrGetIdempotentAsync(
        Guid newJobId,
        string idempotencyKey,
        string requestHash,
        string language,
        string filePath,
        CancellationToken cancellationToken,
        string? creationCorrelationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        _dbContext.ChangeTracker.Clear();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var existingRecord = await _dbContext.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Key == idempotencyKey, cancellationToken);

            if (existingRecord is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return await ResolveExistingIdempotentRecordAsync(existingRecord, requestHash, cancellationToken);
            }

            var now = DateTimeOffset.UtcNow;
            var createdStatus = JobStatus.Created.ToString();

            var jobEntity = new JobEntity
            {
                Id = newJobId,
                Status = createdStatus,
                Language = language,
                FilePath = filePath,
                IdempotencyKey = idempotencyKey,
                RequestHash = requestHash,
                CreationCorrelationId = creationCorrelationId,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            var idempotencyEntity = new IdempotencyRecordEntity
            {
                Key = idempotencyKey,
                RequestHash = requestHash,
                JobId = newJobId,
                CreatedAtUtc = now
            };

            var historyEntity = new JobStatusHistoryEntity
            {
                JobId = newJobId,
                FromStatus = null,
                ToStatus = createdStatus,
                Note = null,
                ChangedAtUtc = now
            };

            _dbContext.Jobs.Add(jobEntity);
            _dbContext.IdempotencyRecords.Add(idempotencyEntity);
            _dbContext.JobStatusHistory.Add(historyEntity);

            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            return new CreateJobStorageResult(CreateJobStorageStatus.Created, ToJobRecord(jobEntity));
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();

            var existingRecord = await _dbContext.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Key == idempotencyKey, cancellationToken);

            if (existingRecord is not null)
            {
                return await ResolveExistingIdempotentRecordAsync(existingRecord, requestHash, cancellationToken);
            }

            throw;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<JobRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var entity = await _dbContext.Jobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

        return entity is null ? null : ToJobRecord(entity);
    }

    /// <summary>
    /// Atomically transitions the earliest <c>Created</c> job to <c>Running</c> in SQLite
    /// and writes a <c>Created -&gt; Running</c> status history row in the same transaction.
    /// Returns a <see cref="JobRecord"/> whose <see cref="Job"/> is in <see cref="JobStatus.Created"/>
    /// state so <see cref="Dispatcher.RunAsync"/> can call <c>job.Start()</c>.
    /// </summary>
    public async Task<JobRecord?> TryClaimNextCreatedJobAsync(CancellationToken cancellationToken)
    {
        _dbContext.ChangeTracker.Clear();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var createdStatus = JobStatus.Created.ToString();
            var runningStatus = JobStatus.Running.ToString();

            var candidate = await _dbContext.Jobs
                .AsNoTracking()
                .Where(j => j.Status == createdStatus)
                .OrderBy(j => j.CreatedAtUtc)
                .ThenBy(j => j.Id)
                .FirstOrDefaultAsync(cancellationToken);

            if (candidate is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var updatedRows = await _dbContext.Jobs
                .Where(j => j.Id == candidate.Id && j.Status == createdStatus)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(j => j.Status, runningStatus)
                        .SetProperty(j => j.UpdatedAtUtc, now),
                    cancellationToken);

            if (updatedRows != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            _dbContext.JobStatusHistory.Add(new JobStatusHistoryEntity
            {
                JobId = candidate.Id,
                FromStatus = createdStatus,
                ToStatus = runningStatus,
                Note = null,
                ChangedAtUtc = now
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            // Invariant: return Job in Created state because Dispatcher.RunAsync calls job.Start().
            return new JobRecord(
                candidate.Id,
                new Job(),
                candidate.Language,
                candidate.FilePath,
                candidate.IdempotencyKey,
                candidate.RequestHash,
                candidate.CreatedAtUtc,
                now,
                candidate.CreationCorrelationId);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task SaveJobOutcomeAsync(JobRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(record.Job);

        var state = record.Job.State;
        if (state.Status is not (JobStatus.Done or JobStatus.Failed))
        {
            throw new InvalidOperationException(
                $"Job outcome must be in terminal state Done or Failed, but was {state.Status}.");
        }

        _dbContext.ChangeTracker.Clear();

        var runningStatus = JobStatus.Running.ToString();
        var nextStatus = state.Status.ToString();
        var now = DateTimeOffset.UtcNow;

        string? resultText = null;
        long? resultWordCount = null;
        long? resultCharacterCount = null;
        string? failureCode = null;
        string? failureDetail = null;
        string? failureToolCode = null;

        if (state.Status == JobStatus.Done)
        {
            if (state.Result is null)
            {
                throw new InvalidOperationException("Completed job must have a non-null result.");
            }

            resultText = state.Result.Text;
            resultWordCount = state.Result.WordCount;
            resultCharacterCount = state.Result.CharacterCount;
        }
        else
        {
            var failure = state.Failure
                ?? new JobFailure("processing_failed", state.ErrorReason ?? "Job processing failed.");

            failureCode = failure.Code;
            failureDetail = failure.Detail;
            failureToolCode = failure.ToolCode;
        }

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var updatedRows = await _dbContext.Jobs
                .Where(j => j.Id == record.Id && j.Status == runningStatus)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(j => j.Status, nextStatus)
                        .SetProperty(j => j.UpdatedAtUtc, now)
                        .SetProperty(j => j.ResultText, resultText)
                        .SetProperty(j => j.ResultWordCount, resultWordCount)
                        .SetProperty(j => j.ResultCharacterCount, resultCharacterCount)
                        .SetProperty(j => j.FailureCode, failureCode)
                        .SetProperty(j => j.FailureDetail, failureDetail)
                        .SetProperty(j => j.FailureToolCode, failureToolCode),
                    cancellationToken);

            if (updatedRows != 1)
            {
                var currentStatusValue = await _dbContext.Jobs
                    .AsNoTracking()
                    .Where(j => j.Id == record.Id)
                    .Select(j => j.Status)
                    .FirstOrDefaultAsync(cancellationToken);

                if (currentStatusValue is null)
                {
                    throw new InvalidOperationException($"Job '{record.Id}' was not found.");
                }

                var currentStatus = Enum.Parse<JobStatus>(currentStatusValue, ignoreCase: false);
                throw new InvalidJobTransitionException(currentStatus, state.Status);
            }

            _dbContext.JobStatusHistory.Add(new JobStatusHistoryEntity
            {
                JobId = record.Id,
                FromStatus = runningStatus,
                ToStatus = nextStatus,
                Note = state.Status == JobStatus.Failed ? failureCode : null,
                ChangedAtUtc = now
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<int> RecoverInterruptedJobsAsync(CancellationToken cancellationToken)
    {
        _dbContext.ChangeTracker.Clear();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var runningStatus = JobStatus.Running.ToString();
            var runningEntities = await _dbContext.Jobs
                .Where(j => j.Status == runningStatus)
                .ToListAsync(cancellationToken);

            if (runningEntities.Count == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return 0;
            }

            var pairs = runningEntities
                .Select(entity => (Entity: entity, DomainJob: Job.Rehydrate(new JobState(JobStatus.Running))))
                .ToList();

            Dispatcher.RecoverInterruptedJobs(pairs.Select(pair => pair.DomainJob));

            var now = DateTimeOffset.UtcNow;
            foreach (var (entity, domainJob) in pairs)
            {
                var state = domainJob.State;
                entity.Status = state.Status.ToString();
                entity.ResultText = null;
                entity.ResultWordCount = null;
                entity.ResultCharacterCount = null;
                entity.FailureCode = state.Failure?.Code;
                entity.FailureDetail = state.Failure?.Detail ?? state.ErrorReason;
                entity.FailureToolCode = state.Failure?.ToolCode;
                entity.UpdatedAtUtc = now;

                _dbContext.JobStatusHistory.Add(new JobStatusHistoryEntity
                {
                    JobId = entity.Id,
                    FromStatus = runningStatus,
                    ToStatus = entity.Status,
                    Note = entity.FailureCode,
                    ChangedAtUtc = now
                });
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            return pairs.Count;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<CreateJobStorageResult> ResolveExistingIdempotentRecordAsync(
        IdempotencyRecordEntity existingRecord,
        string requestHash,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(existingRecord.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return new CreateJobStorageResult(CreateJobStorageStatus.IdempotencyConflict, null);
        }

        var existingJob = await _dbContext.Jobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == existingRecord.JobId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Idempotency record '{existingRecord.Key}' references missing job '{existingRecord.JobId}'.");

        return new CreateJobStorageResult(CreateJobStorageStatus.ExistingMatched, ToJobRecord(existingJob));
    }

    private static JobRecord ToJobRecord(JobEntity entity)
    {
        var status = Enum.Parse<JobStatus>(entity.Status, ignoreCase: false);
        var state = status switch
        {
            JobStatus.Done => new JobState(
                JobStatus.Done,
                Result: new JobResult(
                    entity.ResultText ?? string.Empty,
                    entity.ResultWordCount ?? 0,
                    entity.ResultCharacterCount ?? 0)),
            JobStatus.Failed => CreateFailedState(entity),
            _ => new JobState(status)
        };

        return new JobRecord(
            entity.Id,
            Job.Rehydrate(state),
            entity.Language,
            entity.FilePath,
            entity.IdempotencyKey,
            entity.RequestHash,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            entity.CreationCorrelationId);
    }

    private static JobState CreateFailedState(JobEntity entity)
    {
        var failure = new JobFailure(
            entity.FailureCode ?? "processing_failed",
            entity.FailureDetail ?? "Job processing failed.")
        {
            ToolCode = entity.FailureToolCode
        };

        return new JobState(JobStatus.Failed, ErrorReason: failure.Detail)
        {
            Failure = failure
        };
    }
}
