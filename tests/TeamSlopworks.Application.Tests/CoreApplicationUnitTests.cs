using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Tests;

public sealed class CoreApplicationUnitTests
{
    [Fact]
    public void test_tool_registry_when_tool_registered_returns_same_instance_by_exact_name()
    {
        // Arrange
        var registry = new ToolRegistry();
        var tool = new NamedTool("ocr");
        registry.Register(tool);

        // Act
        var found = registry.TryGet("ocr", out var registered);

        // Assert
        Assert.True(found);
        Assert.Same(tool, registered);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("OCR")]
    [InlineData("unknown_op")]
    public void test_tool_registry_when_name_unknown_or_wrong_case_or_blank_returns_false(string name)
    {
        // Arrange
        var registry = new ToolRegistry();
        registry.Register(new NamedTool("ocr"));

        // Act
        var found = registry.TryGet(name, out var tool);

        // Assert
        Assert.False(found);
        Assert.Null(tool);
    }

    [Fact]
    public void test_tool_registry_when_duplicate_name_registered_throws_argument_exception()
    {
        // Arrange
        var registry = new ToolRegistry();
        var original = new NamedTool("statistics");
        registry.Register(original);
        var duplicate = new NamedTool("statistics");

        // Act
        var exception = Record.Exception(() => registry.Register(duplicate));

        // Assert
        Assert.Equal("tool", Assert.IsType<ArgumentException>(exception).ParamName);
        Assert.True(registry.TryGet("statistics", out var registered));
        Assert.Same(original, registered);
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task test_ocr_tool_when_valid_stream_and_supported_language_calls_adapter_once_and_returns_text(
        string language)
    {
        // Arrange
        using var stream = new MemoryStream([1, 2]);
        using var cancellation = new CancellationTokenSource();
        var adapter = new OcrAdapterSpy();
        var tool = new OcrTool(adapter);
        var input = new OcrToolInput(stream, language);

        // Act
        var result = await tool.ExecuteAsync(input, cancellation.Token);

        // Assert
        Assert.Equal("recognized text", Assert.IsType<ToolResult<string>.Success>(result).Value);
        var call = Assert.Single(adapter.Calls);
        Assert.Same(stream, call.Stream);
        Assert.Equal(language, call.Language);
        Assert.Equal(cancellation.Token, call.Token);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("de")]
    [InlineData("RU")]
    [InlineData("fr")]
    public async Task test_ocr_tool_when_language_unsupported_returns_invalid_parameters_without_calling_adapter(
        string language)
    {
        // Arrange
        using var stream = new MemoryStream([1, 2]);
        var adapter = new OcrAdapterSpy();
        var tool = new OcrTool(adapter);
        var input = new OcrToolInput(stream, language);

        // Act
        var result = await tool.ExecuteAsync(input, CancellationToken.None);

        // Assert
        Assert.Equal("invalid_parameters", Assert.IsType<ToolResult<string>.Failure>(result).Error.Code);
        Assert.Empty(adapter.Calls);
    }

    [Fact]
    public async Task test_ocr_tool_when_stream_is_null_returns_invalid_parameters_without_calling_adapter()
    {
        // Arrange
        var adapter = new OcrAdapterSpy();
        var tool = new OcrTool(adapter);
        var input = new OcrToolInput(null!, "ru");

        // Act
        var result = await tool.ExecuteAsync(input, CancellationToken.None);

        // Assert
        Assert.Equal("invalid_parameters", Assert.IsType<ToolResult<string>.Failure>(result).Error.Code);
        Assert.Empty(adapter.Calls);
    }

    [Fact]
    public async Task test_ocr_tool_when_input_is_null_returns_invalid_parameters_without_calling_adapter()
    {
        // Arrange
        var adapter = new OcrAdapterSpy();
        var tool = new OcrTool(adapter);

        // Act
        var result = await tool.ExecuteAsync(null!, CancellationToken.None);

        // Assert
        Assert.Equal("invalid_parameters", Assert.IsType<ToolResult<string>.Failure>(result).Error.Code);
        Assert.Empty(adapter.Calls);
    }

    [Theory]
    [InlineData("hello world", 2L, 11L)]
    [InlineData("  one \t two\nthree  ", 3L, 19L)]
    [InlineData("привет мир", 2L, 10L)]
    [InlineData("", 0L, 0L)]
    public async Task test_statistics_tool_when_valid_text_counts_words_and_characters(
        string text, long expectedWords, long expectedCharacters)
    {
        // Arrange
        var tool = new StatisticsTool();
        var input = new StatisticsToolInput(text);

        // Act
        var result = await tool.ExecuteAsync(input, CancellationToken.None);

        // Assert
        var output = Assert.IsType<ToolResult<StatisticsToolOutput>.Success>(result).Value;
        Assert.Equal(new StatisticsToolOutput(expectedWords, expectedCharacters), output);
    }

    [Fact]
    public async Task test_statistics_tool_when_text_is_null_returns_invalid_parameters()
    {
        // Arrange
        var tool = new StatisticsTool();
        var input = new StatisticsToolInput(null!);

        // Act
        var result = await tool.ExecuteAsync(input, CancellationToken.None);

        // Assert
        Assert.Equal("invalid_parameters", Assert.IsType<ToolResult<StatisticsToolOutput>.Failure>(result).Error.Code);
    }

    [Fact]
    public async Task test_statistics_tool_when_input_is_null_returns_invalid_parameters()
    {
        // Arrange
        var tool = new StatisticsTool();

        // Act
        var result = await tool.ExecuteAsync(null!, CancellationToken.None);

        // Assert
        Assert.Equal("invalid_parameters", Assert.IsType<ToolResult<StatisticsToolOutput>.Failure>(result).Error.Code);
    }

    [Fact]
    public async Task test_dispatcher_when_plan_invokes_unknown_operation_fails_job_with_tool_code()
    {
        // Arrange
        var job = new Job();
        var dispatcher = new Dispatcher(new ToolRegistry());
        var plan = InvokeTool("unknown_op");

        // Act
        await dispatcher.RunAsync(job, plan);

        // Assert
        Assert.Equal(JobStatus.Failed, job.Status);
        var failure = Assert.IsType<JobFailure>(job.Failure);
        Assert.Equal("processing_failed", failure.Code);
        Assert.Equal("unknown_operation", failure.ToolCode);
        Assert.Null(job.Result);
    }

    [Fact]
    public async Task test_dispatcher_when_tool_contract_mismatches_fails_job_with_tool_contract_mismatch()
    {
        // Arrange
        var job = new Job();
        var wrongTool = new StubTool<int, string>("custom", () => new ToolResult<string>.Success("unused"));
        var registry = new ToolRegistry();
        registry.Register(wrongTool);
        var dispatcher = new Dispatcher(registry);
        var plan = InvokeTool("custom");

        // Act
        await dispatcher.RunAsync(job, plan);

        // Assert
        Assert.Equal(JobStatus.Failed, job.Status);
        var failure = Assert.IsType<JobFailure>(job.Failure);
        Assert.Equal("processing_failed", failure.Code);
        Assert.Equal("tool_contract_mismatch", failure.ToolCode);
        Assert.Equal(0, wrongTool.CallCount);
    }

    [Fact]
    public async Task test_dispatcher_when_tool_throws_exception_fails_job_safely_without_leaking_exception()
    {
        // Arrange
        const string privateMessage = "secret db error";
        var job = new Job();
        var tool = new StubTool<int, JobResult>("custom", () => throw new InvalidOperationException(privateMessage));
        var registry = new ToolRegistry();
        registry.Register(tool);
        var dispatcher = new Dispatcher(registry);
        var plan = InvokeTool("custom");

        // Act
        await dispatcher.RunAsync(job, plan);

        // Assert
        Assert.Equal(1, tool.CallCount);
        Assert.Equal(JobStatus.Failed, job.Status);
        var failure = Assert.IsType<JobFailure>(job.Failure);
        Assert.Equal("processing_failed", failure.Code);
        Assert.DoesNotContain(privateMessage, failure.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Null(job.Result);
    }

    [Fact]
    public async Task test_dispatcher_when_plan_throws_exception_fails_job_safely_without_leaking_exception()
    {
        // Arrange
        const string privateMessage = "secret plan error";
        var job = new Job();
        var dispatcher = new Dispatcher(new ToolRegistry());
        JobPlan plan = (_, _) => throw new InvalidOperationException(privateMessage);

        // Act
        await dispatcher.RunAsync(job, plan);

        // Assert
        Assert.Equal(JobStatus.Failed, job.Status);
        var failure = Assert.IsType<JobFailure>(job.Failure);
        Assert.Equal("processing_failed", failure.Code);
        Assert.DoesNotContain(privateMessage, failure.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Null(job.Result);
    }

    [Fact]
    public async Task test_dispatcher_when_job_is_null_throws_argument_null()
    {
        // Arrange
        var dispatcher = new Dispatcher(new ToolRegistry());
        var planCalls = 0;
        JobPlan plan = (_, _) =>
        {
            planCalls++;
            return Task.FromResult<ToolResult<JobResult>>(new ToolResult<JobResult>.Success(new JobResult("", 0, 0)));
        };

        // Act
        var exception = await Record.ExceptionAsync(() => dispatcher.RunAsync(null!, plan));

        // Assert
        Assert.Equal("job", Assert.IsType<ArgumentNullException>(exception).ParamName);
        Assert.Equal(0, planCalls);
    }

    [Fact]
    public async Task test_dispatcher_when_plan_is_null_throws_argument_null_and_preserves_state()
    {
        // Arrange
        var dispatcher = new Dispatcher(new ToolRegistry());
        var job = new Job();
        var initialState = job.State;

        // Act
        var exception = await Record.ExceptionAsync(() => dispatcher.RunAsync(job, null!));

        // Assert
        Assert.Equal("plan", Assert.IsType<ArgumentNullException>(exception).ParamName);
        Assert.Same(initialState, job.State);
    }

    [Theory]
    [InlineData("ocr_timeout")]
    [InlineData("ocr_invalid_response")]
    [InlineData("ocr_unavailable")]
    [InlineData("unreadable_document")]
    public async Task test_dispatcher_when_tool_returns_domain_error_preserves_error_code(string code)
    {
        // Arrange
        var job = new Job();
        var error = new ToolError(code, "OCR could not process the document.");
        var tool = new StubTool<int, JobResult>("custom", () => new ToolResult<JobResult>.Failure(error));
        var registry = new ToolRegistry();
        registry.Register(tool);
        var dispatcher = new Dispatcher(registry);
        var plan = InvokeTool("custom");

        // Act
        await dispatcher.RunAsync(job, plan);

        // Assert
        Assert.Equal(1, tool.CallCount);
        Assert.Equal(new JobState(JobStatus.Failed, ErrorReason: error.Message)
        {
            Failure = new JobFailure(code, error.Message)
        }, job.State);
    }

    [Fact]
    public void test_dispatcher_when_recover_interrupted_jobs_fails_only_running_jobs()
    {
        // Arrange
        var created = new Job();
        var running = new Job();
        running.Start();
        var done = new Job();
        done.Start();
        done.Complete(new JobResult("saved", 1, 5));
        var failed = new Job();
        failed.Start();
        failed.Fail("Original failure.");
        var createdState = created.State;
        var doneState = done.State;
        var failedState = failed.State;

        // Act
        Dispatcher.RecoverInterruptedJobs([created, running, done, failed]);

        // Assert
        Assert.Same(createdState, created.State);
        Assert.Same(doneState, done.State);
        Assert.Same(failedState, failed.State);
        Assert.Equal(JobStatus.Failed, running.Status);
        Assert.Equal("processing_interrupted", Assert.IsType<JobFailure>(running.Failure).Code);
        Assert.Null(running.Result);
    }

    private static JobPlan InvokeTool(string operation) =>
        (tools, token) => tools.InvokeAsync<int, JobResult>(operation, 42, token);

    private sealed class NamedTool(string name) : ITool
    {
        public string Name { get; } = name;
    }

    private sealed class OcrAdapterSpy : IOcrAdapter
    {
        public List<(Stream Stream, string Language, CancellationToken Token)> Calls { get; } = [];

        public Task<ToolResult<string>> RecognizeAsync(Stream pdfStream, string language, CancellationToken cancellationToken)
        {
            Calls.Add((pdfStream, language, cancellationToken));
            return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success("recognized text"));
        }
    }

    private sealed class StubTool<TInput, TOutput>(string name, Func<ToolResult<TOutput>> execute) : ITool<TInput, TOutput>
    {
        public string Name { get; } = name;
        public int CallCount { get; private set; }

        public Task<ToolResult<TOutput>> ExecuteAsync(TInput input, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(execute());
        }
    }
}
