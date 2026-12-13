using System.Collections.Frozen;
using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Processing;

/// <summary>
/// Bounded retry policy for OCR calls.
/// </summary>
/// <remarks>
/// Only <c>ocr_timeout</c> failures are retried, as required by
/// <c>docs/tool-contract.md</c>. Recognizing a PDF is a pure operation without
/// side effects in the external OCR service, so repeating a timed-out attempt
/// cannot duplicate or corrupt state on the provider side.
/// The total time budget is owned by <see cref="OcrTimeoutPolicy"/>: it cancels
/// the token that flows through <see cref="ExecuteAsync"/>, and the policy never
/// starts another attempt once that token is cancelled.
/// </remarks>
public sealed class OcrRetryPolicy
{
    /// <summary>
    /// Error codes that are safe to retry. Every other OCR failure is terminal.
    /// </summary>
    public static FrozenSet<string> RetryableErrorCodes { get; } =
        new[] { "ocr_timeout" }.ToFrozenSet(StringComparer.Ordinal);

    public static OcrRetryPolicy Default { get; } = new(1, TimeSpan.Zero);

    public OcrRetryPolicy(int maxRetries = 1, TimeSpan? retryDelay = null)
    {
        if (maxRetries < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRetries),
                maxRetries,
                "maxRetries must be greater than or equal to zero.");
        }

        var effectiveRetryDelay = retryDelay ?? TimeSpan.Zero;
        if (effectiveRetryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retryDelay),
                effectiveRetryDelay,
                "retryDelay must be greater than or equal to zero.");
        }

        MaxRetries = maxRetries;
        RetryDelay = effectiveRetryDelay;
    }

    public int MaxRetries { get; }

    public TimeSpan RetryDelay { get; }

    /// <summary>
    /// Returns <see langword="true"/> when the failed attempt may be repeated.
    /// </summary>
    /// <param name="error">Failure returned by the completed attempt.</param>
    /// <param name="attemptNumber">One-based number of the attempt that just failed.</param>
    public bool ShouldRetry(ToolError error, int attemptNumber)
    {
        ArgumentNullException.ThrowIfNull(error);

        return attemptNumber >= 1
            && attemptNumber <= MaxRetries
            && RetryableErrorCodes.Contains(error.Code);
    }

    /// <summary>
    /// Executes the supplied operation until it succeeds, fails permanently, or
    /// exhausts <see cref="MaxRetries"/>.
    /// </summary>
    /// <param name="executeAttempt">
    /// Operation to run. Receives the one-based attempt number and the cancellation token.
    /// </param>
    /// <param name="cancellationToken">
    /// Total time budget token. When it is already cancelled, no further attempt is started.
    /// </param>
    public async Task<ToolResult<string>> ExecuteAsync(
        Func<int, CancellationToken, Task<ToolResult<string>>> executeAttempt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executeAttempt);

        var attempt = 1;
        var result = await executeAttempt(attempt, cancellationToken);

        while (result is ToolResult<string>.Failure failure
            && ShouldRetry(failure.Error, attempt)
            && !cancellationToken.IsCancellationRequested)
        {
            if (RetryDelay > TimeSpan.Zero)
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }

            attempt++;
            result = await executeAttempt(attempt, cancellationToken);
        }

        return result;
    }
}
