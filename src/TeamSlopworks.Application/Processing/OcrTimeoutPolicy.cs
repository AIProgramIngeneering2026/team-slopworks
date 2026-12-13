using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Processing;

public sealed class OcrTimeoutPolicy(TimeSpan attemptTimeout, TimeSpan totalTimeout)
{
    public static OcrTimeoutPolicy Unlimited { get; } = new(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    public TimeSpan AttemptTimeout { get; } = attemptTimeout;

    public TimeSpan TotalTimeout { get; } = totalTimeout;

    public Task<ToolResult<T>> ExecuteTotalAsync<T>(
        Func<CancellationToken, Task<ToolResult<T>>> operation,
        CancellationToken shutdownToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return operation(shutdownToken);
    }

    public Task<ToolResult<T>> ExecuteAttemptAsync<T>(
        Func<CancellationToken, Task<ToolResult<T>>> attempt,
        CancellationToken operationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        return attempt(operationToken);
    }
}
