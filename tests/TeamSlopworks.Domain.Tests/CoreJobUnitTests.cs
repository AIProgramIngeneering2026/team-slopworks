using TeamSlopworks.Domain;

namespace TeamSlopworks.Domain.Tests;

public sealed class CoreJobUnitTests
{
    [Theory]
    [InlineData(JobStatus.Created, JobStatus.Done)]
    [InlineData(JobStatus.Created, JobStatus.Failed)]
    [InlineData(JobStatus.Running, JobStatus.Running)]
    [InlineData(JobStatus.Done, JobStatus.Running)]
    [InlineData(JobStatus.Done, JobStatus.Done)]
    [InlineData(JobStatus.Done, JobStatus.Failed)]
    [InlineData(JobStatus.Failed, JobStatus.Running)]
    [InlineData(JobStatus.Failed, JobStatus.Done)]
    [InlineData(JobStatus.Failed, JobStatus.Failed)]
    public void test_job_when_transition_is_invalid_throws_and_preserves_state(
        JobStatus currentStatus, JobStatus requestedStatus)
    {
        // Arrange
        var job = CreateJob(currentStatus);
        var originalState = job.State;
        Action transition = requestedStatus switch
        {
            JobStatus.Running => job.Start,
            JobStatus.Done => () => job.Complete(new JobResult("new text", 2, 8)),
            JobStatus.Failed => () => job.Fail("New failure."),
            _ => throw new ArgumentOutOfRangeException(nameof(requestedStatus))
        };

        // Act
        var exception = Record.Exception(transition);

        // Assert
        var error = Assert.IsType<InvalidJobTransitionException>(exception);
        Assert.Equal(currentStatus, error.CurrentStatus);
        Assert.Equal(requestedStatus, error.RequestedStatus);
        Assert.Same(originalState, job.State);
    }

    [Fact]
    public void test_job_when_started_and_completed_exposes_done_state_with_result()
    {
        // Arrange
        var job = new Job();
        var result = new JobResult("parsed text", 2, 11);

        // Act
        job.Start();
        var runningState = job.State;
        job.Complete(result);

        // Assert
        Assert.Equal(new JobState(JobStatus.Running), runningState);
        Assert.Equal(new JobState(JobStatus.Done, Result: result), job.State);
    }

    [Fact]
    public void test_job_when_started_and_failed_with_failure_object_preserves_code_detail_and_tool_code()
    {
        // Arrange
        var job = new Job();
        var failure = new JobFailure("processing_failed", "Missing operation.") { ToolCode = "unknown_operation" };

        // Act
        job.Start();
        job.Fail(failure);

        // Assert
        Assert.Equal(new JobState(JobStatus.Failed, ErrorReason: failure.Detail) { Failure = failure }, job.State);
    }

    [Theory]
    [InlineData(JobStatus.Done)]
    [InlineData(JobStatus.Failed)]
    public void test_job_when_rehydrated_from_terminal_state_keeps_snapshot_and_blocks_further_transitions(
        JobStatus terminalStatus)
    {
        // Arrange
        var savedState = CreateJob(terminalStatus).State;

        // Act
        var job = Job.Rehydrate(savedState);
        var startException = Record.Exception(job.Start);
        var completeException = Record.Exception(() => job.Complete(new JobResult("replacement", 1, 11)));
        var failException = Record.Exception(() => job.Fail("Replacement failure."));

        // Assert
        Assert.IsType<InvalidJobTransitionException>(startException);
        Assert.IsType<InvalidJobTransitionException>(completeException);
        Assert.IsType<InvalidJobTransitionException>(failException);
        Assert.Equal(savedState, job.State);
    }

    [Fact]
    public void test_job_when_complete_receives_null_result_throws_argument_null()
    {
        // Arrange
        var job = CreateJob(JobStatus.Running);
        var originalState = job.State;

        // Act
        var exception = Record.Exception(() => job.Complete(null!));

        // Assert
        Assert.Equal("result", Assert.IsType<ArgumentNullException>(exception).ParamName);
        Assert.Same(originalState, job.State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void test_job_when_fail_receives_blank_reason_throws_argument_exception(string? reason)
    {
        // Arrange
        var job = CreateJob(JobStatus.Running);
        var originalState = job.State;

        // Act
        var exception = Record.Exception(() => job.Fail(reason!));

        // Assert
        Assert.Equal("errorReason", Assert.IsAssignableFrom<ArgumentException>(exception).ParamName);
        Assert.Same(originalState, job.State);
    }

    private static Job CreateJob(JobStatus status)
    {
        var job = new Job();
        if (status == JobStatus.Created)
        {
            return job;
        }

        job.Start();
        switch (status)
        {
            case JobStatus.Done:
                job.Complete(new JobResult("original", 1, 8));
                break;
            case JobStatus.Failed:
                job.Fail(new JobFailure("processing_failed", "Original failure.") { ToolCode = "original_error" });
                break;
        }

        return job;
    }
}
