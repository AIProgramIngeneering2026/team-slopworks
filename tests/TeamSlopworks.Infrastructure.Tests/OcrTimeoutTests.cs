using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Processing;
using TeamSlopworks.TestSupport;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class OcrTimeoutTests
{
    private static readonly byte[] SamplePdf = "%PDF-1.7\n(Hello OCR)\n%%EOF"u8.ToArray();

    [Fact]
    public async Task Dispatcher_WhenOcrHangs_FailsJobWithTimeoutAndNoResult()
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(new FakeOcrResponse(HangForever: true));

        var job = await RunJobAsync(server, attemptTimeoutMs: 900, totalTimeoutMs: 3000);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("ocr_timeout", job.Failure?.Code);
        Assert.Null(job.Result);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Dispatcher_WhenOcrIsSlow_StopsAtTotalDeadline()
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(new FakeOcrResponse(DelayBeforeHeaders: TimeSpan.FromSeconds(4)));

        var job = await RunJobAsync(
            server, attemptTimeoutMs: 750, totalTimeoutMs: 1100, retryDelay: TimeSpan.FromSeconds(5));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("ocr_timeout", job.Failure?.Code);
        Assert.Null(job.Result);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Dispatcher_WhenOcrRespondsWithinBudget_CompletesJobWithStatistics()
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(new FakeOcrResponse(
            Body: """{"status":"ok","language":"en","text":"Hello OCR world","pageCount":1}""",
            DelayBeforeHeaders: TimeSpan.FromMilliseconds(30)));

        var job = await RunJobAsync(server, attemptTimeoutMs: 1000, totalTimeoutMs: 2000);

        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal(new JobResult("Hello OCR world", 3, 15), job.Result);
        Assert.Null(job.Failure);
        Assert.Single(server.Requests);
    }

    private static async Task<Job> RunJobAsync(
        FakeOcrServer server, int attemptTimeoutMs, int totalTimeoutMs, TimeSpan? retryDelay = null)
    {
        using var httpClient = new HttpClient();
        var policy = new OcrTimeoutPolicy(
            TimeSpan.FromMilliseconds(attemptTimeoutMs), TimeSpan.FromMilliseconds(totalTimeoutMs));
        var adapter = new HttpOcrAdapter(
            httpClient,
            Options.Create(new OcrOptions { BaseUrl = server.BaseUri.ToString() }),
            new OcrResponseValidator(),
            policy);
        var registry = new ToolRegistry();
        registry.Register(new OcrTool(adapter));
        registry.Register(new StatisticsTool());
        var dispatcher = new Dispatcher(registry);
        var job = new Job();
        var plan = DocumentProcessingPlan.Create(
            _ => ValueTask.FromResult<Stream>(new MemoryStream(SamplePdf)),
            "en",
            timeoutPolicy: policy,
            retryPolicy: new OcrRetryPolicy(maxRetries: 1, retryDelay: retryDelay));

        await dispatcher.RunAsync(job, plan).WaitAsync(TimeSpan.FromSeconds(4));

        return job;
    }
}
