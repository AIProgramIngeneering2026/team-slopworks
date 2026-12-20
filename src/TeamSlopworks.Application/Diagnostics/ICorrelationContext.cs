namespace TeamSlopworks.Application.Diagnostics;

public interface ICorrelationContext
{
    string? CorrelationId { get; }
    Guid? JobId { get; }
    IDisposable BeginScope(string? correlationId, Guid? jobId = null);
}
