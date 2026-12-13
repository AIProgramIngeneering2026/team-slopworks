using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Processing;

public sealed class OcrTimeoutPolicy
{
    public static OcrTimeoutPolicy Unlimited { get; } = new(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    public OcrTimeoutPolicy(TimeSpan attemptTimeout, TimeSpan totalTimeout)
    {
        if (attemptTimeout != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(attemptTimeout, TimeSpan.Zero);
        }

        if (totalTimeout != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(totalTimeout, TimeSpan.Zero);
        }

        AttemptTimeout = attemptTimeout;
        TotalTimeout = totalTimeout;
    }

    public TimeSpan AttemptTimeout { get; }

    public TimeSpan TotalTimeout { get; }

    public async Task<ToolResult<T>> ExecuteTotalAsync<T>(
        Func<CancellationToken, Task<ToolResult<T>>> operation,
        CancellationToken shutdownToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        shutdownToken.ThrowIfCancellationRequested();

        if (TotalTimeout == Timeout.InfiniteTimeSpan)
        {
            return await operation(shutdownToken);
        }

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        totalCts.CancelAfter(TotalTimeout);
        try
        {
            return await operation(totalCts.Token);
        }
        catch (OperationCanceledException) when (!shutdownToken.IsCancellationRequested && totalCts.IsCancellationRequested)
        {
            return new ToolResult<T>.Failure(new ToolError(
                "ocr_timeout", $"OCR operation exceeded total timeout of {(int)TotalTimeout.TotalMilliseconds} ms."));
        }
    }

    public async Task<ToolResult<T>> ExecuteAttemptAsync<T>(
        Func<CancellationToken, Task<ToolResult<T>>> attempt,
        CancellationToken operationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        operationToken.ThrowIfCancellationRequested();

        if (AttemptTimeout == Timeout.InfiniteTimeSpan)
        {
            return await attempt(operationToken);
        }

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
        attemptCts.CancelAfter(AttemptTimeout);
        try
        {
            return await attempt(attemptCts.Token);
        }
        catch (OperationCanceledException) when (!operationToken.IsCancellationRequested && attemptCts.IsCancellationRequested)
        {
            return new ToolResult<T>.Failure(new ToolError(
                "ocr_timeout", $"OCR attempt exceeded timeout of {(int)AttemptTimeout.TotalMilliseconds} ms."));
        }
    }
}
