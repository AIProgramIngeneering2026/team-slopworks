using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Diagnostics;

public interface IJobEventLogger
{
    void LogJobCreated(Guid jobId, string correlationId, string language, string outcome);
    void LogJobFetched(Guid jobId, string correlationId, JobStatus status);
    void LogJobStarted(Guid jobId, string? creationCorrelationId, string language);
    void LogJobCompleted(Guid jobId, string? creationCorrelationId, long wordCount, long characterCount);
    void LogJobFailed(Guid jobId, string? creationCorrelationId, string errorCode, string? detail);
    void LogExternalOcrAttempt(
        Guid? jobId,
        string? correlationId,
        string outcome,
        string? errorCode = null,
        int? httpStatus = null);
}
