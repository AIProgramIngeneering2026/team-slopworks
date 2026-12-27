using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TeamSlopworks.Application.Analysis;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Persistence.Entities;

namespace TeamSlopworks.Infrastructure.Persistence;

public sealed class JobSuggestionRepository(AppDbContext dbContext) : IJobSuggestionRepository
{
    private static readonly JsonSerializerOptions EvidenceJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));

    public async Task<JobSuggestionRecord?> GetByJobIdAsync(
        Guid jobId,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        var entity = await _dbContext.JobSuggestions
            .AsNoTracking()
            .Include(s => s.Decision)
            .FirstOrDefaultAsync(
                s => s.JobId == jobId && s.AttemptNumber == attemptNumber,
                cancellationToken);

        return entity is null ? null : ToRecord(entity);
    }

    public async Task<(JobSuggestionRecord Record, bool Created)> SaveOrGetSuggestionAsync(
        JobSuggestionRecord candidate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(candidate.Suggestion);

        _dbContext.ChangeTracker.Clear();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var existing = await _dbContext.JobSuggestions
                .AsNoTracking()
                .Include(s => s.Decision)
                .FirstOrDefaultAsync(
                    s => s.JobId == candidate.JobId && s.AttemptNumber == candidate.AttemptNumber,
                    cancellationToken);

            if (existing is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return (ToRecord(existing), false);
            }

            var entity = new JobSuggestionEntity
            {
                Id = candidate.Id,
                JobId = candidate.JobId,
                AttemptNumber = candidate.AttemptNumber,
                Action = candidate.Suggestion.Action,
                Reason = candidate.Suggestion.Reason,
                EvidenceJson = JsonSerializer.Serialize(candidate.Suggestion.Evidence, EvidenceJsonOptions),
                Confidence = candidate.Suggestion.Confidence,
                CreatedAtUtc = candidate.CreatedAtUtc.ToUniversalTime(),
                AnalysisCorrelationId = candidate.CorrelationId
            };

            _dbContext.JobSuggestions.Add(entity);
            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            return (ToRecord(entity), true);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();

            var existing = await _dbContext.JobSuggestions
                .AsNoTracking()
                .Include(s => s.Decision)
                .FirstOrDefaultAsync(
                    s => s.JobId == candidate.JobId && s.AttemptNumber == candidate.AttemptNumber,
                    cancellationToken);

            if (existing is not null)
            {
                return (ToRecord(existing), false);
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

    public async Task<RecordDecisionStorageResult> RecordDecisionAsync(
        Guid jobId,
        Guid suggestionId,
        string choice,
        string comment,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(choice);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment);

        _dbContext.ChangeTracker.Clear();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var suggestion = await _dbContext.JobSuggestions
                .AsNoTracking()
                .Include(s => s.Decision)
                .FirstOrDefaultAsync(
                    s => s.Id == suggestionId && s.JobId == jobId,
                    cancellationToken);

            if (suggestion is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new RecordDecisionStorageResult(RecordDecisionStorageStatus.NotFound, null);
            }

            if (suggestion.Decision is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ResolveExistingDecision(suggestion, choice, comment);
            }

            var decisionEntity = new OperatorDecisionEntity
            {
                SuggestionId = suggestionId,
                JobId = jobId,
                Choice = choice,
                Comment = comment,
                DecidedAtUtc = DateTimeOffset.UtcNow,
                DecisionCorrelationId = correlationId
            };

            _dbContext.OperatorDecisions.Add(decisionEntity);
            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            suggestion.Decision = decisionEntity;
            return new RecordDecisionStorageResult(RecordDecisionStorageStatus.Saved, ToRecord(suggestion));
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();

            var reloaded = await _dbContext.JobSuggestions
                .AsNoTracking()
                .Include(s => s.Decision)
                .FirstOrDefaultAsync(
                    s => s.Id == suggestionId && s.JobId == jobId,
                    cancellationToken);

            if (reloaded?.Decision is not null)
            {
                return ResolveExistingDecision(reloaded, choice, comment);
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

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
        or SqliteException { SqliteExtendedErrorCode: 1555 or 2067 }; // PRIMARYKEY or UNIQUE

    private static RecordDecisionStorageResult ResolveExistingDecision(
        JobSuggestionEntity suggestion,
        string choice,
        string comment)
    {
        var existing = suggestion.Decision!;
        var isSame =
            string.Equals(existing.Choice, choice, StringComparison.Ordinal) &&
            string.Equals(existing.Comment, comment, StringComparison.Ordinal);

        return new RecordDecisionStorageResult(
            isSame ? RecordDecisionStorageStatus.IdempotentReplay : RecordDecisionStorageStatus.Conflict,
            ToRecord(suggestion));
    }

    private static JobSuggestionRecord ToRecord(JobSuggestionEntity entity)
    {
        var evidence = JsonSerializer.Deserialize<List<SuggestionEvidence>>(
            entity.EvidenceJson,
            EvidenceJsonOptions) ?? [];

        var suggestion = new AgentSuggestion(
            entity.Action,
            entity.Reason,
            evidence,
            entity.Confidence);

        OperatorDecision? decision = entity.Decision is null
            ? null
            : new OperatorDecision(
                entity.Decision.SuggestionId,
                entity.Decision.JobId,
                entity.Decision.Choice,
                entity.Decision.Comment,
                entity.Decision.DecidedAtUtc,
                entity.Decision.DecisionCorrelationId);

        return new JobSuggestionRecord(
            entity.Id,
            entity.JobId,
            entity.AttemptNumber,
            suggestion,
            entity.CreatedAtUtc,
            entity.AnalysisCorrelationId,
            decision);
    }
}
