#pragma warning disable IDE1006 // Test names follow the practice naming convention.

using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Tests;

public sealed class AiEdgeCaseTests
{
    [Theory]
    [InlineData("ocr_unavailable")]
    [InlineData("ocr_invalid_response")]
    [InlineData("unreadable_document")]
    public async Task test_document_plan_when_ocr_fails_with_non_timeout_error_does_not_retry(string code)
    {
        // Arrange
        var job = new Job();
        var error = new ToolError(code, "OCR could not recognize the document.");
        var adapter = new SpyOcrAdapter((_, _) => new ToolResult<string>.Failure(error));
        var dispatcher = CreateDispatcher(adapter);
        using var pdf = new MemoryStream([42]);
        var openCount = 0;
        var plan = DocumentProcessingPlan.Create(_ =>
        {
            openCount++;
            return ValueTask.FromResult<Stream>(pdf);
        }, "ru");

        // Act
        await dispatcher.RunAsync(job, plan);

        // Assert
        Assert.Equal(1, openCount);
        Assert.Same(pdf, Assert.Single(adapter.Inputs));
        Assert.False(pdf.CanRead);
        Assert.Equal(new JobState(JobStatus.Failed, ErrorReason: error.Message)
        {
            Failure = new JobFailure(code, error.Message)
        }, job.State);
    }

    [Fact]
    public async Task test_document_plan_when_ocr_times_out_once_reopens_fresh_stream_and_succeeds()
    {
        // Arrange
        var job = new Job();
        using var first = new MemoryStream([42]);
        using var second = new MemoryStream([42]);
        var streams = new Queue<MemoryStream>([first, second]);
        var positions = new List<long>();
        var firstWasClosed = false;
        var adapter = new SpyOcrAdapter((pdf, _) =>
        {
            positions.Add(pdf.Position);
            pdf.ReadByte();
            return ReferenceEquals(pdf, first)
                ? new ToolResult<string>.Failure(new ToolError("ocr_timeout", "OCR timed out."))
                : new ToolResult<string>.Success("Привет 🚀 мир");
        });
        var dispatcher = CreateDispatcher(adapter);
        var plan = DocumentProcessingPlan.Create(_ =>
        {
            var pdf = streams.Dequeue();
            if (ReferenceEquals(pdf, second))
            {
                firstWasClosed = !first.CanRead;
            }

            return ValueTask.FromResult<Stream>(pdf);
        }, "ru");

        // Act
        await dispatcher.RunAsync(job, plan);

        // Assert
        Assert.Collection(adapter.Inputs, pdf => Assert.Same(first, pdf), pdf => Assert.Same(second, pdf));
        Assert.Equal([0L, 0L], positions);
        Assert.True(firstWasClosed);
        Assert.False(second.CanRead);
        Assert.Equal(new JobState(JobStatus.Done, new JobResult("Привет 🚀 мир", 3, 12)), job.State);
    }

    [Fact]
    public async Task test_document_plan_when_cancelled_between_ocr_attempts_fails_as_interrupted()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var job = new Job();
        using var pdf = new MemoryStream([42]);
        var openCount = 0;
        var adapter = new SpyOcrAdapter((_, _) =>
        {
            cancellation.Cancel();
            return new ToolResult<string>.Failure(new ToolError("ocr_timeout", "OCR timed out."));
        });
        var dispatcher = CreateDispatcher(adapter);
        var plan = DocumentProcessingPlan.Create(_ =>
        {
            openCount++;
            return ValueTask.FromResult<Stream>(pdf);
        }, "ru");

        // Act
        var error = await Record.ExceptionAsync(() => dispatcher.RunAsync(job, plan, cancellation.Token));

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(1, openCount);
        Assert.Same(pdf, Assert.Single(adapter.Inputs));
        Assert.False(pdf.CanRead);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("processing_interrupted", job.Failure?.Code);
        Assert.Null(job.Result);
    }

    [Fact]
    public async Task test_tool_invoker_when_tool_throws_unrequested_operation_canceled_maps_to_processing_failed()
    {
        // Arrange
        var job = new Job();
        using var pdf = new MemoryStream([42]);
        var adapter = new SpyOcrAdapter((_, _) => throw new OperationCanceledException("Adapter timeout."));
        var dispatcher = CreateDispatcher(adapter);
        ToolResult<string>? invocation = null;

        // Act
        await dispatcher.RunAsync(job, async (tools, token) =>
        {
            invocation = await tools.InvokeAsync<OcrToolInput, string>(OcrTool.ToolName, new(pdf, "ru"), token);
            return invocation is ToolResult<string>.Failure failure
                ? new ToolResult<JobResult>.Failure(failure.Error)
                : new ToolResult<JobResult>.Success(new JobResult("unexpected", 1, 10));
        });

        // Assert
        var error = Assert.IsType<ToolResult<string>.Failure>(invocation).Error;
        Assert.Equal("processing_failed", error.Code);
        Assert.Same(pdf, Assert.Single(adapter.Inputs));
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(new JobFailure(error.Code, error.Message), job.Failure);
        Assert.Null(job.Result);
    }

    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("   \t\r\n", 0, 6)]
    [InlineData("Привет 🚀 мир", 3, 12)]
    public async Task test_statistics_tool_when_text_has_unicode_surrogate_pairs_and_whitespace_counts_runes_and_words(
        string text, long words, long characters)
    {
        // Arrange
        var tool = new StatisticsTool();
        var input = new StatisticsToolInput(text);

        // Act
        var result = await tool.ExecuteAsync(input, CancellationToken.None);

        // Assert
        var success = Assert.IsType<ToolResult<StatisticsToolOutput>.Success>(result);
        Assert.Equal(new StatisticsToolOutput(words, characters), success.Value);
    }

    [Fact]
    public async Task test_inmemory_repository_when_concurrent_claim_only_one_worker_gets_job()
    {
        // Arrange
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();
        await repository.CreateOrGetIdempotentAsync(id, "key", "hash", "ru", "document.pdf", CancellationToken.None);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return await repository.TryClaimNextCreatedJobAsync(CancellationToken.None);
        })).ToArray();
        start.SetResult();
        var claims = await Task.WhenAll(workers);
        var stored = await repository.GetByIdAsync(id, CancellationToken.None);

        // Assert
        var winner = Assert.IsType<JobRecord>(Assert.Single(claims, claim => claim is not null));
        Assert.Equal(7, claims.Count(claim => claim is null));
        Assert.Equal(id, winner.Id);
        Assert.Equal(JobStatus.Created, winner.Job.Status);
        Assert.Equal(JobStatus.Running, stored?.Job.Status);
    }

    private static Dispatcher CreateDispatcher(IOcrAdapter adapter)
    {
        var registry = new ToolRegistry();
        registry.Register(new OcrTool(adapter));
        registry.Register(new StatisticsTool());
        return new Dispatcher(registry);
    }

    private sealed class SpyOcrAdapter(Func<Stream, CancellationToken, ToolResult<string>> recognize) : IOcrAdapter
    {
        public List<Stream> Inputs { get; } = [];

        public Task<ToolResult<string>> RecognizeAsync(Stream pdfStream, string language, CancellationToken cancellationToken)
        {
            Inputs.Add(pdfStream);
            return Task.FromResult(recognize(pdfStream, cancellationToken));
        }
    }
}
