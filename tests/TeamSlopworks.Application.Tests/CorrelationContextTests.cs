using TeamSlopworks.Application.Diagnostics;

namespace TeamSlopworks.Application.Tests;

public sealed class CorrelationContextTests
{
    [Fact]
    public async Task BeginScope_RestoresOuterValuesAfterNestedAsyncScope()
    {
        var context = new CorrelationContext();
        var jobId = Guid.NewGuid();

        using (context.BeginScope("outer", jobId))
        {
            using (context.BeginScope(null))
            {
                await Task.Yield();
                Assert.Null(context.CorrelationId);
                Assert.Equal(jobId, context.JobId);
            }

            Assert.Equal("outer", context.CorrelationId);
            Assert.Equal(jobId, context.JobId);
        }

        Assert.Null(context.CorrelationId);
        Assert.Null(context.JobId);
    }

    [Fact]
    public async Task BeginScope_KeepsParallelAsyncFlowsIndependent()
    {
        var context = new CorrelationContext();
        var firstJob = Guid.NewGuid();
        var secondJob = Guid.NewGuid();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task ReadAfterAwaitAsync(string id, Guid jobId)
        {
            using var scope = context.BeginScope(id, jobId);
            await resume.Task;
            Assert.Equal(id, context.CorrelationId);
            Assert.Equal(jobId, context.JobId);
        }

        var first = ReadAfterAwaitAsync("first", firstJob);
        var second = ReadAfterAwaitAsync("second", secondJob);
        Assert.Null(context.CorrelationId);
        Assert.Null(context.JobId);
        resume.SetResult();
        await Task.WhenAll(first, second);
    }
}
