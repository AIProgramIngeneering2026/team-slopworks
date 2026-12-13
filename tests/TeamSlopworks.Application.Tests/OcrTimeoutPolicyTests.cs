using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Tests;

public sealed class OcrTimeoutPolicyTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData(0, 100, "attemptTimeout")]
    [InlineData(-2, 100, "attemptTimeout")]
    [InlineData(100, 0, "totalTimeout")]
    [InlineData(100, -2, "totalTimeout")]
    public void Constructor_RejectsNonPositiveFiniteTimeouts(
        int attemptMilliseconds,
        int totalMilliseconds,
        string parameterName)
    {
        Assert.Throws<ArgumentOutOfRangeException>(parameterName, () => new OcrTimeoutPolicy(
            TimeSpan.FromMilliseconds(attemptMilliseconds), TimeSpan.FromMilliseconds(totalMilliseconds)));
    }

    [Fact]
    public async Task Unlimited_UsesOriginalTokenForOperationAndAttempt()
    {
        var policy = OcrTimeoutPolicy.Unlimited;
        using var shutdown = new CancellationTokenSource();

        var result = await policy.ExecuteTotalAsync(
            operationToken =>
            {
                Assert.Equal(shutdown.Token, operationToken);
                return policy.ExecuteAttemptAsync(
                    attemptToken =>
                    {
                        Assert.Equal(shutdown.Token, attemptToken);
                        return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success("text"));
                    },
                    operationToken);
            },
            shutdown.Token);

        Assert.Equal(Timeout.InfiniteTimeSpan, policy.AttemptTimeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, policy.TotalTimeout);
        Assert.Equal("text", Assert.IsType<ToolResult<string>.Success>(result).Value);
    }

    [Fact]
    public async Task ExecuteAttemptAsync_WhenAttemptHangs_ReturnsAttemptTimeout()
    {
        var policy = new OcrTimeoutPolicy(TimeSpan.FromMilliseconds(150), Timeout.InfiniteTimeSpan);

        var result = await policy.ExecuteAttemptAsync(WaitForCancellationAsync, CancellationToken.None)
            .WaitAsync(TestDeadline);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("ocr_timeout", failure.Error.Code);
        Assert.Equal("OCR attempt exceeded timeout of 150 ms.", failure.Error.Message);
    }

    [Fact]
    public async Task ExecuteTotalAsync_WhenBudgetExpiresDuringRetry_DoesNotStartAnotherAttempt()
    {
        var policy = new OcrTimeoutPolicy(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(350));
        var retry = new OcrRetryPolicy(maxRetries: 2);
        var attempts = 0;

        var result = await policy.ExecuteTotalAsync(
            operationToken => retry.ExecuteAsync(
                async (attemptNumber, token) =>
                {
                    attempts++;
                    if (attemptNumber == 1)
                    {
                        return new ToolResult<string>.Failure(new ToolError("ocr_timeout", "Temporary timeout."));
                    }

                    return await policy.ExecuteAttemptAsync(WaitForCancellationAsync, token);
                },
                operationToken),
            CancellationToken.None).WaitAsync(TestDeadline);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("ocr_timeout", failure.Error.Code);
        Assert.Equal("OCR operation exceeded total timeout of 350 ms.", failure.Error.Message);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ExecuteTotalAsync_WhenShutdownCancelsAnActiveAttempt_PropagatesCancellation()
    {
        var policy = new OcrTimeoutPolicy(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        using var shutdown = new CancellationTokenSource();
        var enteredAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var operation = policy.ExecuteTotalAsync(
            operationToken => policy.ExecuteAttemptAsync(
                attemptToken =>
                {
                    enteredAttempt.SetResult();
                    return WaitForCancellationAsync(attemptToken);
                },
                operationToken),
            shutdown.Token);

        await enteredAttempt.Task.WaitAsync(TestDeadline);
        await shutdown.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TestDeadline));
    }

    [Fact]
    public async Task ExecuteMethods_WhenAlreadyCancelled_DoNotInvokeDelegates()
    {
        var policy = OcrTimeoutPolicy.Unlimited;
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => policy.ExecuteTotalAsync<string>(
            _ => throw new InvalidOperationException("The operation was invoked."), cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => policy.ExecuteAttemptAsync<string>(
            _ => throw new InvalidOperationException("The attempt was invoked."), cancelled));
    }

    private static async Task<ToolResult<string>> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("The delay should only complete through cancellation.");
    }
}
