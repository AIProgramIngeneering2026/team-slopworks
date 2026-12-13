using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Processing;
using TeamSlopworks.TestSupport;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class OcrContractAndContentTests
{
    private const string ValidBody = """{"status":"ok","language":"ru","text":"Valid text","pageCount":1}""";
    private static readonly byte[] SamplePdf = "%PDF-1.7\n(Hello OCR)\n%%EOF"u8.ToArray();

    [Theory]
    [InlineData(null, "1")]
    [InlineData("text/plain", "1")]
    [InlineData("text/html", "1")]
    [InlineData("application/octet-stream", "1")]
    [InlineData("application/json", null)]
    [InlineData("application/json", "2")]
    public async Task ReadableBodyWithInvalidHeaders_FailsJob(string? contentType, string? contractVersion)
    {
        var job = await RunJobAsync(new FakeOcrResponse(
            ContentType: contentType, ContractVersion: contractVersion, Body: ValidBody));

        AssertFailed(job, "ocr_invalid_response");
    }

    [Theory]
    [InlineData(201, "ocr_invalid_response")]
    [InlineData(204, "ocr_invalid_response")]
    [InlineData(302, "ocr_invalid_response")]
    [InlineData(400, "ocr_invalid_response")]
    [InlineData(404, "ocr_invalid_response")]
    [InlineData(408, "ocr_timeout")]
    [InlineData(422, "unreadable_document")]
    [InlineData(500, "ocr_unavailable")]
    [InlineData(502, "ocr_unavailable")]
    [InlineData(503, "ocr_unavailable")]
    [InlineData(504, "ocr_timeout")]
    [InlineData(599, "ocr_unavailable")]
    public async Task NonOkStatusWithValidHeaders_FailsJobWithMappedCode(int statusCode, string expectedCode)
    {
        var job = await RunJobAsync(new FakeOcrResponse(
            StatusCode: statusCode, Body: statusCode == 204 ? string.Empty : ValidBody));

        AssertFailed(job, expectedCode);
    }

    [Fact]
    public async Task RedirectWithLocation_FailsJobWithoutFollowingRedirect()
    {
        await using var server = new FakeOcrServer();
        server.Enqueue(new FakeOcrResponse(
            StatusCode: 302,
            ExtraHeaders: new Dictionary<string, string> { ["Location"] = "/redirected" }));
        server.SetDefaultResponse(new FakeOcrResponse(Body: ValidBody));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Ocr:BaseUrl"] = server.BaseUri.ToString() })
            .Build();
        var services = new ServiceCollection();
        services.AddProcessing(configuration);
        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<Dispatcher>();

        var job = await RunPlanAsync(dispatcher);

        AssertFailed(job, "ocr_invalid_response");
        Assert.Equal("/v1/ocr/recognize", Assert.Single(server.Requests).Path);
    }

    [Theory]
    [InlineData("application/json; charset=utf-8", "1", "ru", "Valid text", 2, 10)]
    [InlineData("Application/JSON; charset=utf-8", " 1 ", "RU", "", 0, 0)]
    public async Task ValidContract_CompletesJob(
        string contentType, string contractVersion, string responseLanguage, string text, long words, long characters)
    {
        var body = $$"""{"status":"ok","language":"{{responseLanguage}}","text":"{{text}}","pageCount":1}""";

        var job = await RunJobAsync(new FakeOcrResponse(
            ContentType: contentType, ContractVersion: contractVersion, Body: body));

        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Null(job.Failure);
        Assert.Equal(new JobResult(text, words, characters), job.Result);
    }

    [Fact]
    public async Task Regression_ValidHeadersWithErrorStatusInBody_FailsJob()
    {
        var job = await RunJobAsync(new FakeOcrResponse(
            StatusCode: 200,
            ContentType: "application/json; charset=utf-8",
            ContractVersion: "1",
            Body: """{"status":"error","language":"ru","text":"OCR engine failed on page 1","pageCount":0}"""));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("ocr_invalid_response", job.Failure?.Code);
        Assert.Null(job.Result);
    }

    [Theory]
    [InlineData("""{"language":"ru","text":"Valid text","pageCount":1}""")]
    [InlineData("""{"status":1,"language":"ru","text":"Valid text","pageCount":1}""")]
    [InlineData("""{"status":"OK","language":"ru","text":"Valid text","pageCount":1}""")]
    [InlineData("""{"status":"partial","language":"ru","text":"Valid text","pageCount":1}""")]
    [InlineData("""{"status":"ok","language":"ru","text":"Valid text"}""")]
    [InlineData("""{"status":"ok","language":"ru","text":"Valid text","pageCount":0}""")]
    [InlineData("""{"status":"ok","language":"ru","text":"Valid text","pageCount":-1}""")]
    [InlineData("""{"status":"ok","language":"ru","text":"Valid text","pageCount":1.5}""")]
    [InlineData("""{"status":"ok","language":"ru","text":"Valid text","pageCount":"1"}""")]
    [InlineData("""{"status":"ok","text":"Valid text","pageCount":1}""")]
    [InlineData("""{"status":"ok","language":null,"text":"Valid text","pageCount":1}""")]
    [InlineData("""{"status":"ok","language":"en","text":"Valid text","pageCount":1}""")]
    [InlineData("""{"status":"ok","language":"ru","pageCount":1}""")]
    [InlineData("""{"status":"ok","language":"ru","text":null,"pageCount":1}""")]
    [InlineData("""{"status":"ok","language":"ru","text":1,"pageCount":1}""")]
    [InlineData("""{"status":"ok","language":"ru","text":"\uD800","pageCount":1}""")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("""{"status":"ok","language":"ru","text":"Valid text","pageCount":1""")]
    public async Task InvalidBodyWithValidHeaders_FailsJob(string body)
    {
        var job = await RunJobAsync(new FakeOcrResponse(Body: body));

        AssertFailed(job, "ocr_invalid_response");
    }

    private static async Task<Job> RunJobAsync(FakeOcrResponse response)
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(response);
        using var httpClient = new HttpClient();
        var adapter = new HttpOcrAdapter(
            httpClient,
            Options.Create(new OcrOptions { BaseUrl = server.BaseUri.ToString() }),
            new OcrResponseValidator(),
            OcrTimeoutPolicy.Unlimited);
        var registry = new ToolRegistry();
        registry.Register(new OcrTool(adapter));
        registry.Register(new StatisticsTool());
        return await RunPlanAsync(new Dispatcher(registry));
    }

    private static async Task<Job> RunPlanAsync(Dispatcher dispatcher)
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var plan = DocumentProcessingPlan.Create(
            _ => ValueTask.FromResult<Stream>(new MemoryStream(SamplePdf)), "ru");
        var job = new Job();

        await dispatcher.RunAsync(job, plan, cancellationSource.Token);

        return job;
    }

    private static void AssertFailed(Job job, string expectedCode)
    {
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(expectedCode, job.Failure?.Code);
        Assert.Null(job.Result);
    }
}
