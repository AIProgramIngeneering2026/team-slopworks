using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Processing;

public sealed class OcrRetryPolicy(int maxRetries = 1, TimeSpan? retryDelay = null)
{
    public static OcrRetryPolicy Default { get; } = new(1, TimeSpan.Zero);

    public int MaxRetries { get; } = maxRetries;

    public TimeSpan RetryDelay { get; } = retryDelay ?? TimeSpan.Zero;

    public bool ShouldRetry(ToolError error, int attemptNumber) =>
        attemptNumber <= MaxRetries && error.Code == "ocr_timeout";

    public async Task<ToolResult<string>> ExecuteAsync(
        Func<int, CancellationToken, Task<ToolResult<string>>> executeAttempt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executeAttempt);
        var attempt = 1;
        var result = await executeAttempt(attempt, cancellationToken);
        while (result is ToolResult<string>.Failure failure && ShouldRetry(failure.Error, attempt))
        {
            attempt++;
            result = await executeAttempt(attempt, cancellationToken);
        }

        return result;
    }
}
