using Microsoft.Extensions.Logging;
using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Infrastructure.Diagnostics;

public sealed class JobEventLogger(ILogger<JobEventLogger> logger) : IJobEventLogger
{
    public void LogJobCreated(Guid jobId, string correlationId, string language, string outcome)
    {
        logger.LogInformation(
            "Job creation: {operation} {job_id} {correlation_id} {language} {outcome}",
            "job.create",
            jobId,
            LogRedactor.Sanitize(correlationId),
            LogRedactor.Sanitize(language),
            LogRedactor.Sanitize(outcome));
    }

    public void LogJobFetched(Guid jobId, string correlationId, JobStatus status)
    {
        logger.LogInformation(
            "Job read: {operation} {job_id} {correlation_id} {outcome}",
            "job.get",
            jobId,
            LogRedactor.Sanitize(correlationId),
            status.ToString().ToLowerInvariant());
    }

    public void LogJobStarted(Guid jobId, string? creationCorrelationId, string language)
    {
        var correlationId = LogRedactor.Sanitize(creationCorrelationId);
        logger.LogInformation(
            "Job started: {operation} {job_id} {correlation_id} {creation_correlation_id} {language} {outcome}",
            "job.start",
            jobId,
            correlationId,
            correlationId,
            LogRedactor.Sanitize(language),
            "started");
    }

    public void LogJobCompleted(Guid jobId, string? creationCorrelationId, long wordCount, long characterCount)
    {
        var correlationId = LogRedactor.Sanitize(creationCorrelationId);
        logger.LogInformation(
            "Job completed: {operation} {job_id} {correlation_id} {creation_correlation_id} {outcome} {word_count} {character_count}",
            "job.complete",
            jobId,
            correlationId,
            correlationId,
            "done",
            wordCount,
            characterCount);
    }

    public void LogJobFailed(Guid jobId, string? creationCorrelationId, string errorCode, string? detail)
    {
        var correlationId = LogRedactor.Sanitize(creationCorrelationId);
        logger.LogWarning(
            "Job failed: {operation} {job_id} {correlation_id} {creation_correlation_id} {outcome} {error_code} {error_detail}",
            "job.fail",
            jobId,
            correlationId,
            correlationId,
            "failed",
            LogRedactor.Sanitize(errorCode),
            LogRedactor.IsSafeErrorDetail(detail) ? string.Empty : LogRedactor.Redacted);
    }

    public void LogExternalOcrAttempt(
        Guid? jobId,
        string? correlationId,
        string outcome,
        string? errorCode = null,
        int? httpStatus = null)
    {
        var level = string.Equals(outcome, "succeeded", StringComparison.OrdinalIgnoreCase)
            ? LogLevel.Information
            : LogLevel.Warning;
        var safeCorrelationId = LogRedactor.Sanitize(correlationId);
        logger.Log(
            level,
            "External OCR attempt: {operation} {job_id} {correlation_id} {creation_correlation_id} {outcome} {error_code} {http_status}",
            "ocr.recognize",
            jobId,
            safeCorrelationId,
            safeCorrelationId,
            LogRedactor.Sanitize(outcome),
            errorCode is null ? null : LogRedactor.Sanitize(errorCode),
            httpStatus);
    }

    public void LogJobAnalysis(
        Guid jobId,
        Guid? suggestionId,
        string correlationId,
        string outcome,
        string? errorCode = null,
        string? reason = null)
    {
        var safeOutcome = LogRedactor.Sanitize(outcome);
        var level = safeOutcome is "created" or "existing" ? LogLevel.Information : LogLevel.Warning;
        logger.Log(
            level,
            "Job analysis: {operation} {job_id} {suggestion_id} {correlation_id} {outcome} {error_code} {reason}",
            "job.analysis",
            jobId,
            suggestionId,
            LogRedactor.Sanitize(correlationId),
            safeOutcome,
            errorCode is null ? null : LogRedactor.Sanitize(errorCode),
            reason is null ? null : LogRedactor.Sanitize(reason));
    }

    public void LogOperatorDecision(
        Guid jobId,
        Guid suggestionId,
        string correlationId,
        string choice,
        string outcome,
        string? errorCode = null)
    {
        var safeOutcome = LogRedactor.Sanitize(outcome);
        // JobAnalysisService reports "saved" for a persisted decision; the P8 log contract uses "decided".
        if (string.Equals(safeOutcome, "saved", StringComparison.Ordinal))
        {
            safeOutcome = "decided";
        }

        var level = safeOutcome is "decided" or "idempotent_replay" ? LogLevel.Information : LogLevel.Warning;
        logger.Log(
            level,
            "Operator decision: {operation} {job_id} {suggestion_id} {correlation_id} {choice} {outcome} {error_code}",
            "job.decision",
            jobId,
            suggestionId,
            LogRedactor.Sanitize(correlationId),
            LogRedactor.Sanitize(choice),
            safeOutcome,
            errorCode is null ? null : LogRedactor.Sanitize(errorCode));
    }
}
