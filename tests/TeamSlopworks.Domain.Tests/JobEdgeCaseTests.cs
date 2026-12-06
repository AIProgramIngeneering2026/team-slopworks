#pragma warning disable IDE1006 // Test names follow the practice naming convention.

namespace TeamSlopworks.Domain.Tests;

public sealed class JobEdgeCaseTests
{
    [Fact]
    public async Task test_job_when_concurrent_complete_and_fail_race_exactly_one_wins()
    {
        // Arrange
        var job = new Job();
        job.Start();
        var result = new JobResult("text", 1, 4);
        var failure = new JobFailure("ocr_unavailable", "OCR is unavailable.");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<Exception?> RunTransitionAsync(Action transition) => Task.Run<Exception?>(async () =>
        {
            await start.Task;
            return Record.Exception(transition);
        });

        // Act
        var complete = RunTransitionAsync(() => job.Complete(result));
        var fail = RunTransitionAsync(() => job.Fail(failure));
        start.SetResult();
        var outcomes = await Task.WhenAll(complete, fail);

        // Assert
        Assert.Single(outcomes, outcome => outcome is null);
        var rejected = Assert.IsType<InvalidJobTransitionException>(
            Assert.Single(outcomes, outcome => outcome is not null));
        var completed = outcomes[0] is null;
        var expectedState = completed
            ? new JobState(JobStatus.Done, result)
            : new JobState(JobStatus.Failed, ErrorReason: failure.Detail) { Failure = failure };

        Assert.Equal(expectedState, job.State);
        Assert.Equal(expectedState.Status, rejected.CurrentStatus);
        Assert.Equal(completed ? JobStatus.Failed : JobStatus.Done, rejected.RequestedStatus);
    }

    [Fact]
    public void test_job_rehydrate_when_state_is_null_throws_argument_null()
    {
        // Arrange
        JobState state = null!;

        // Act
        var error = Record.Exception(() => Job.Rehydrate(state));

        // Assert
        Assert.Equal("state", Assert.IsType<ArgumentNullException>(error).ParamName);
    }

    [Theory]
    [InlineData(" \t", "OCR is unavailable.", "failure.Code")]
    [InlineData("ocr_unavailable", "\r\n ", "failure.Detail")]
    public void test_job_fail_when_code_or_detail_whitespace_throws_argument_exception(
        string code, string detail, string parameter)
    {
        // Arrange
        var job = new Job();
        job.Start();
        var failure = new JobFailure(code, detail);
        var running = job.State;

        // Act
        var error = Record.Exception(() => job.Fail(failure));

        // Assert
        Assert.Equal(parameter, Assert.IsType<ArgumentException>(error).ParamName);
        Assert.Same(running, job.State);
    }
}
