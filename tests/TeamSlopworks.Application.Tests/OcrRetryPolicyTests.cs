using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Tests;

public sealed class OcrRetryPolicyTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(-5)]
    public void ConstructorRejectsNegativeMaxRetries(int maxRetries)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OcrRetryPolicy(maxRetries));
    }

    [Fact]
    public void ConstructorRejectsNegativeRetryDelay()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new OcrRetryPolicy(1, TimeSpan.FromMilliseconds(-1)));
    }

    [Fact]
    public void DefaultPolicyAllowsSingleRetryWithoutDelay()
    {
        Assert.Equal(1, OcrRetryPolicy.Default.MaxRetries);
        Assert.Equal(TimeSpan.Zero, OcrRetryPolicy.Default.RetryDelay);
        Assert.Equal(["ocr_timeout"], OcrRetryPolicy.RetryableErrorCodes);
    }

    [Fact]
    public void ShouldRetryRejectsNullError()
    {
        var policy = new OcrRetryPolicy();

        Assert.Throws<ArgumentNullException>(() => policy.ShouldRetry(null!, 1));
    }

    [Theory]
    [InlineData("ocr_timeout", 1, true)]
    [InlineData("ocr_timeout", 2, false)]
    [InlineData("ocr_timeout", 0, false)]
    [InlineData("ocr_timeout", -1, false)]
    [InlineData("ocr_invalid_response", 1, false)]
    [InlineData("ocr_unavailable", 1, false)]
    [InlineData("unreadable_document", 1, false)]
    [InlineData("invalid_parameters", 1, false)]
    public void ShouldRetryAllowsOnlyTimeoutWithinRetryBudget(
        string code,
        int attemptNumber,
        bool expected)
    {
        var policy = new OcrRetryPolicy(1);

        var actual = policy.ShouldRetry(new ToolError(code, "failure"), attemptNumber);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ExecuteAsyncReturnsSuccessWithoutRetryWhenFirstAttemptSucceeds()
    {
        var policy = new OcrRetryPolicy(1);
        var attempts = new List<int>();

        var result = await policy.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(attempt);
                return Task.FromResult(Success("Первый успех"));
            },
            CancellationToken.None);

        var success = Assert.IsType<ToolResult<string>.Success>(result);
        Assert.Equal("Первый успех", success.Value);
        Assert.Equal([1], attempts);
    }

    [Fact]
    public async Task ExecuteAsyncRetriesOnceAfterTimeoutAndReturnsSuccess()
    {
        var policy = new OcrRetryPolicy(1);
        var attempts = new List<int>();

        var result = await policy.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(attempt);
                return Task.FromResult(
                    attempt == 1 ? Failure("ocr_timeout") : Success("Текст после повтора"));
            },
            CancellationToken.None);

        var success = Assert.IsType<ToolResult<string>.Success>(result);
        Assert.Equal("Текст после повтора", success.Value);
        Assert.Equal([1, 2], attempts);
    }

    [Fact]
    public async Task ExecuteAsyncStopsWhenRetryBudgetIsExhausted()
    {
        var policy = new OcrRetryPolicy(1);
        var attempts = new List<int>();

        var result = await policy.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(attempt);
                return Task.FromResult(Failure("ocr_timeout"));
            },
            CancellationToken.None);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("ocr_timeout", failure.Error.Code);
        Assert.Equal([1, 2], attempts);
    }

    [Fact]
    public async Task ExecuteAsyncDoesNotRetryWhenMaxRetriesIsZero()
    {
        var policy = new OcrRetryPolicy(0);
        var attempts = new List<int>();

        var result = await policy.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(attempt);
                return Task.FromResult(Failure("ocr_timeout"));
            },
            CancellationToken.None);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("ocr_timeout", failure.Error.Code);
        Assert.Equal([1], attempts);
    }

    [Theory]
    [InlineData("ocr_invalid_response")]
    [InlineData("ocr_unavailable")]
    [InlineData("unreadable_document")]
    [InlineData("invalid_parameters")]
    public async Task ExecuteAsyncDoesNotRetryTerminalFailures(string code)
    {
        var policy = new OcrRetryPolicy(1);
        var attempts = new List<int>();

        var result = await policy.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(attempt);
                return Task.FromResult(Failure(code));
            },
            CancellationToken.None);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal(code, failure.Error.Code);
        Assert.Equal([1], attempts);
    }

    [Fact]
    public async Task ExecuteAsyncDoesNotStartRetryWhenTotalBudgetIsAlreadyCancelled()
    {
        var policy = new OcrRetryPolicy(1);
        var attempts = new List<int>();
        using var cancellation = new CancellationTokenSource();

        var result = await policy.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(attempt);
                cancellation.Cancel();
                return Task.FromResult(Failure("ocr_timeout"));
            },
            cancellation.Token);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("ocr_timeout", failure.Error.Code);
        Assert.Equal([1], attempts);
    }

    [Fact]
    public async Task ExecuteAsyncPropagatesCancellationThatHappensDuringRetryDelay()
    {
        var policy = new OcrRetryPolicy(1, TimeSpan.FromSeconds(10));
        var attempts = new List<int>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => policy.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(attempt);
                return Task.FromResult(Failure("ocr_timeout"));
            },
            cancellation.Token));

        Assert.Equal([1], attempts);
    }

    [Fact]
    public async Task ExecuteAsyncRejectsNullOperation()
    {
        var policy = new OcrRetryPolicy();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => policy.ExecuteAsync(null!, CancellationToken.None));
    }

    private static ToolResult<string> Success(string value) => new ToolResult<string>.Success(value);

    private static ToolResult<string> Failure(string code) =>
        new ToolResult<string>.Failure(new ToolError(code, $"OCR failed with {code}."));
}
