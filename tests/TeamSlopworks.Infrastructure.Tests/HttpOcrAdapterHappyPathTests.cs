using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure;
using TeamSlopworks.Infrastructure.Processing;
using TeamSlopworks.TestSupport;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class HttpOcrAdapterHappyPathTests
{
    private static readonly byte[] SamplePdf = "%PDF-1.7\n(Hello OCR)\n%%EOF"u8.ToArray();

    [Fact]
    public async Task RecognizeAsync_SendsPdfAndLanguage_ReturnsTextAndKeepsStreamOpen()
    {
        await using var server = new FakeOcrServer();
        server.Enqueue(new FakeOcrResponse(
            StatusCode: 200,
            Body: "{\"status\":\"ok\",\"language\":\"ru\",\"text\":\"Привет мир\",\"pageCount\":1}"));

        using var httpClient = new HttpClient();
        var adapter = CreateAdapter(httpClient, server.BaseUri.ToString());
        using var pdfStream = new MemoryStream(SamplePdf);

        var result = await adapter.RecognizeAsync(pdfStream, "ru", CancellationToken.None);

        var success = Assert.IsType<ToolResult<string>.Success>(result);
        Assert.Equal("Привет мир", success.Value);
        Assert.True(pdfStream.CanRead);

        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/ocr/recognize", request.Path);
        Assert.Equal("ru", request.LanguageHeader);
        Assert.Equal("application/pdf", request.ContentTypeHeader);
        Assert.Equal(SamplePdf, request.BodyBytes);
    }

    [Fact]
    public async Task DispatcherAndPlan_WithHttpOcrAdapter_CompletesJobWithTextAndStatistics()
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(new FakeOcrResponse(
            StatusCode: 200,
            Body: "{\"status\":\"ok\",\"language\":\"en\",\"text\":\"Hello OCR world\",\"pageCount\":2}"));

        using var httpClient = new HttpClient();
        var adapter = CreateAdapter(httpClient, server.BaseUri.ToString());
        var registry = new ToolRegistry();
        registry.Register(new OcrTool(adapter));
        registry.Register(new StatisticsTool());
        var dispatcher = new Dispatcher(registry);

        var job = new Job();
        var plan = DocumentProcessingPlan.Create(
            _ => ValueTask.FromResult<Stream>(new MemoryStream(SamplePdf)),
            "en",
            timeoutPolicy: new OcrTimeoutPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)),
            retryPolicy: new OcrRetryPolicy(1, TimeSpan.Zero));

        await dispatcher.RunAsync(job, plan);

        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Null(job.Failure);
        Assert.Equal(new JobResult("Hello OCR world", 3, 15), job.Result);
        var request = Assert.Single(server.Requests);
        Assert.Equal("en", request.LanguageHeader);
    }

    [Fact]
    public async Task AddProcessing_RegistersHttpOcrAdapterWhenBaseUrlConfigured_AndSimpleWhenEmpty()
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(new FakeOcrResponse(
            Body: "{\"status\":\"ok\",\"language\":\"ru\",\"text\":\"Из DI\",\"pageCount\":1}"));

        var withUrlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ocr:BaseUrl"] = server.BaseUri.ToString().TrimEnd('/'),
                ["Ocr:AttemptTimeoutMs"] = "3000",
                ["Ocr:TotalTimeoutMs"] = "9000",
                ["Ocr:MaxRetries"] = "2",
                ["Ocr:RetryDelayMs"] = "25"
            })
            .Build();

        var withUrlServices = new ServiceCollection();
        withUrlServices.AddProcessing(withUrlConfig);
        await using (var provider = withUrlServices.BuildServiceProvider())
        {
            var adapter = provider.GetRequiredService<IOcrAdapter>();
            Assert.IsType<HttpOcrAdapter>(adapter);

            var timeoutPolicy = provider.GetRequiredService<OcrTimeoutPolicy>();
            Assert.Equal(TimeSpan.FromMilliseconds(3000), timeoutPolicy.AttemptTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(9000), timeoutPolicy.TotalTimeout);

            var retryPolicy = provider.GetRequiredService<OcrRetryPolicy>();
            Assert.Equal(2, retryPolicy.MaxRetries);
            Assert.Equal(TimeSpan.FromMilliseconds(25), retryPolicy.RetryDelay);

            using var pdf = new MemoryStream(SamplePdf);
            var result = await adapter.RecognizeAsync(pdf, "ru", CancellationToken.None);
            var success = Assert.IsType<ToolResult<string>.Success>(result);
            Assert.Equal("Из DI", success.Value);
        }

        var emptyUrlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ocr:BaseUrl"] = ""
            })
            .Build();

        var emptyUrlServices = new ServiceCollection();
        emptyUrlServices.AddProcessing(emptyUrlConfig);
        await using (var provider = emptyUrlServices.BuildServiceProvider())
        {
            var adapter = provider.GetRequiredService<IOcrAdapter>();
            Assert.IsType<SimplePdfOcrAdapter>(adapter);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-valid-uri")]
    [InlineData("ftp://example.com")]
    public void Constructor_InvalidBaseUrl_ThrowsArgumentException(string invalidBaseUrl)
    {
        using var httpClient = new HttpClient();
        var options = Options.Create(new OcrOptions { BaseUrl = invalidBaseUrl });

        Assert.Throws<ArgumentException>(() => new HttpOcrAdapter(
            httpClient,
            options,
            new OcrResponseValidator(),
            OcrTimeoutPolicy.Unlimited));
    }

    [Fact]
    public async Task RecognizeAsync_UnreachablePort_ReturnsOcrUnavailable()
    {
        var unusedPort = GetUnusedLoopbackPort();
        using var httpClient = new HttpClient();
        var adapter = CreateAdapter(httpClient, $"http://127.0.0.1:{unusedPort}/");
        using var pdfStream = new MemoryStream(SamplePdf);

        var result = await adapter.RecognizeAsync(pdfStream, "ru", CancellationToken.None);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("ocr_unavailable", failure.Error.Code);
    }

    [Fact]
    public async Task RecognizeAsync_UnreadableOrNullStream_ReturnsUnreadableDocument()
    {
        await using var server = new FakeOcrServer();
        using var httpClient = new HttpClient();
        var adapter = CreateAdapter(httpClient, server.BaseUri.ToString());

        var closedStream = new MemoryStream(SamplePdf);
        closedStream.Dispose();

        var closedResult = await adapter.RecognizeAsync(closedStream, "ru", CancellationToken.None);
        var closedFailure = Assert.IsType<ToolResult<string>.Failure>(closedResult);
        Assert.Equal("unreadable_document", closedFailure.Error.Code);

        var nullResult = await adapter.RecognizeAsync(null!, "ru", CancellationToken.None);
        var nullFailure = Assert.IsType<ToolResult<string>.Failure>(nullResult);
        Assert.Equal("unreadable_document", nullFailure.Error.Code);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData(408, "ocr_timeout")]
    [InlineData(504, "ocr_timeout")]
    [InlineData(422, "unreadable_document")]
    [InlineData(500, "ocr_unavailable")]
    [InlineData(503, "ocr_unavailable")]
    public async Task RecognizeAsync_ErrorStatusCodes_MapsToExpectedToolErrorCode(
        int statusCode,
        string expectedErrorCode)
    {
        await using var server = new FakeOcrServer();
        server.Enqueue(new FakeOcrResponse(
            StatusCode: statusCode,
            Body: "{\"error\":\"failed\"}"));

        using var httpClient = new HttpClient();
        var adapter = CreateAdapter(httpClient, server.BaseUri.ToString());
        using var pdfStream = new MemoryStream(SamplePdf);

        var result = await adapter.RecognizeAsync(pdfStream, "ru", CancellationToken.None);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal(expectedErrorCode, failure.Error.Code);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"status\":\"ok\"}")]
    [InlineData("{\"text\":123}")]
    [InlineData("[]")]
    public async Task RecognizeAsync_InvalidJsonOrMissingText_ReturnsOcrInvalidResponse(string body)
    {
        await using var server = new FakeOcrServer();
        server.Enqueue(new FakeOcrResponse(StatusCode: 200, Body: body));

        using var httpClient = new HttpClient();
        var adapter = CreateAdapter(httpClient, server.BaseUri.ToString());
        using var pdfStream = new MemoryStream(SamplePdf);

        var result = await adapter.RecognizeAsync(pdfStream, "ru", CancellationToken.None);

        var failure = Assert.IsType<ToolResult<string>.Failure>(result);
        Assert.Equal("ocr_invalid_response", failure.Error.Code);
    }

    [Fact]
    public async Task FakeOcrServer_SupportsQueuedResponsesDelayHeadersAndHangCancellation()
    {
        await using var server = new FakeOcrServer();
        server.Enqueue(new FakeOcrResponse(
            StatusCode: 200,
            ContentType: null,
            ContractVersion: null,
            Body: "{\"text\":\"delayed\"}",
            DelayBeforeHeaders: TimeSpan.FromMilliseconds(30),
            ExtraHeaders: new Dictionary<string, string> { ["X-Custom-Test"] = "yes" }));
        server.Enqueue(new FakeOcrResponse(HangForever: true));

        using var httpClient = new HttpClient();
        using var firstResponse = await httpClient.PostAsync(
            new Uri(server.BaseUri, "v1/ocr/recognize"),
            new ByteArrayContent(SamplePdf));
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Null(firstResponse.Content.Headers.ContentType);
        Assert.False(firstResponse.Headers.Contains("X-Ocr-Contract-Version"));
        Assert.Equal("yes", Assert.Single(firstResponse.Headers.GetValues("X-Custom-Test")));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hangingRequest = httpClient.PostAsync(
            new Uri(server.BaseUri, "v1/ocr/recognize"),
            new ByteArrayContent(SamplePdf),
            cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (server.Requests.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(2, server.Requests.Count);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hangingRequest);
    }

    private static HttpOcrAdapter CreateAdapter(HttpClient httpClient, string baseUrl) =>
        new(
            httpClient,
            Options.Create(new OcrOptions { BaseUrl = baseUrl }),
            new OcrResponseValidator(),
            OcrTimeoutPolicy.Unlimited);

    private static int GetUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
