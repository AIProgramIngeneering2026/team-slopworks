using Microsoft.Extensions.Logging;
using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Infrastructure.Diagnostics;

public sealed class JobEventLogger(ILogger<JobEventLogger> logger) : IJobEventLogger
{
    public void LogJobCreated(Guid jobId, string correlationId, string language, string outcome)
    {
        logger.LogInformation(
            "Job created event: job_id={JobId} correlation_id={CorrelationId} language={Language} outcome={Outcome}",
            jobId,
            LogRedactor.Sanitize(correlationId),
            LogRedactor.Sanitize(language),
            LogRedactor.Sanitize(outcome));
    }

    public void LogJobFetched(Guid jobId, string correlationId, JobStatus status)
    {
        logger.LogInformation(
            "Job fetched event: job_id={JobId} correlation_id={CorrelationId} status={Status}",
            jobId,
            LogRedactor.Sanitize(correlationId),
            status);
    }

    public void LogJobStarted(Guid jobId, string? creationCorrelationId, string language)
    {
        logger.LogInformation(
            "Job started event: job_id={JobId} creation_correlation_id={CreationCorrelationId} language={Language}",
            jobId,
            LogRedactor.Sanitize(creationCorrelationId),
            LogRedactor.Sanitize(language));
    }

    public void LogJobCompleted(Guid jobId, string? creationCorrelationId, long wordCount, long characterCount)
    {
        logger.LogInformation(
            "Job completed event: job_id={JobId} creation_correlation_id={CreationCorrelationId} word_count={WordCount} character_count={CharacterCount}",
            jobId,
            LogRedactor.Sanitize(creationCorrelationId),
            wordCount,
            characterCount);
    }

    public void LogJobFailed(Guid jobId, string? creationCorrelationId, string errorCode, string? detail)
    {
        logger.LogWarning(
            "Job failed event: job_id={JobId} creation_correlation_id={CreationCorrelationId} error_code={ErrorCode} detail={Detail}",
            jobId,
            LogRedactor.Sanitize(creationCorrelationId),
            LogRedactor.Sanitize(errorCode),
            LogRedactor.Sanitize(detail));
    }

    public void LogExternalOcrAttempt(
        Guid? jobId,
        string? correlationId,
        string outcome,
        string? errorCode = null,
        int? httpStatus = null)
    {
        if (string.Equals(outcome, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation(
                "External OCR attempt: job_id={JobId} correlation_id={CorrelationId} outcome={Outcome} http_status={HttpStatus}",
                jobId,
                LogRedactor.Sanitize(correlationId),
                LogRedactor.Sanitize(outcome),
                httpStatus);
            return;
        }

        logger.LogWarning(
            "External OCR attempt: job_id={JobId} correlation_id={CorrelationId} outcome={Outcome} error_code={ErrorCode} http_status={HttpStatus}",
            jobId,
            LogRedactor.Sanitize(correlationId),
            LogRedactor.Sanitize(outcome),
            LogRedactor.Sanitize(errorCode),
            httpStatus);
    }
}
