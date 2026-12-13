using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using TeamSlopworks.TestSupport;

namespace TeamSlopworks.Api.Tests;

public sealed class OcrIntegrationE2ETests
{
    private static readonly byte[] Pdf = "%PDF-1.7\n(x)"u8.ToArray();

    [Fact]
    public async Task test_api_e2e_when_first_ocr_attempt_times_out_retries_once_and_completes_job()
    {
        await using var server = new FakeOcrServer();
        server.Enqueue(new FakeOcrResponse(
            StatusCode: 504,
            Body: "{\"error\":\"gateway timeout\"}"));
        server.Enqueue(new FakeOcrResponse(
            StatusCode: 200,
            Body: "{\"status\":\"ok\",\"language\":\"ru\",\"text\":\"Текст после повтора\",\"pageCount\":1}"));

        var directory = Directory.CreateTempSubdirectory("slopworks-p6-retry-");
        try
        {
            // Arrange
            await using var factory = new OcrFactory(directory.FullName, server.BaseUri);
            var client = factory.CreateClient();

            // Act
            using var created = await PostJobAsync(client, Pdf, "p6-e2e-retry");
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var location = created.Headers.Location
                ?? throw new InvalidOperationException("Missing Location header.");

            using var terminal = await WaitForTerminalAsync(client, location);

            // Assert
            var job = terminal.RootElement;
            Assert.Equal("done", job.GetProperty("status").GetString());
            Assert.False(job.TryGetProperty("error", out _));

            var result = job.GetProperty("result");
            Assert.Equal("Текст после повтора", result.GetProperty("text").GetString());
            Assert.Equal(3L, result.GetProperty("wordCount").GetInt64());
            Assert.Equal(19L, result.GetProperty("characterCount").GetInt64());

            Assert.Equal(2, server.Requests.Count);
            Assert.All(server.Requests, request => Assert.Equal(Pdf, request.BodyBytes));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task test_api_e2e_when_both_ocr_attempts_time_out_marks_job_failed_without_extra_attempt()
    {
        await using var server = new FakeOcrServer();
        server.Enqueue(new FakeOcrResponse(StatusCode: 504, Body: "{\"error\":\"gateway timeout\"}"));
        server.Enqueue(new FakeOcrResponse(StatusCode: 504, Body: "{\"error\":\"gateway timeout\"}"));
        server.SetDefaultResponse(new FakeOcrResponse(StatusCode: 504, Body: "{\"error\":\"gateway timeout\"}"));

        var directory = Directory.CreateTempSubdirectory("slopworks-p6-two-timeouts-");
        try
        {
            // Arrange
            await using var factory = new OcrFactory(directory.FullName, server.BaseUri);
            var client = factory.CreateClient();

            // Act
            using var created = await PostJobAsync(client, Pdf, "p6-e2e-two-timeouts");
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var location = created.Headers.Location
                ?? throw new InvalidOperationException("Missing Location header.");

            using var terminal = await WaitForTerminalAsync(client, location);

            // Assert
            var job = terminal.RootElement;
            Assert.Equal("failed", job.GetProperty("status").GetString());
            Assert.False(job.TryGetProperty("result", out _));

            var error = job.GetProperty("error");
            Assert.Equal("ocr_timeout", error.GetProperty("code").GetString());
            Assert.Equal(504, error.GetProperty("status").GetInt32());
            Assert.Equal(2, server.Requests.Count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(422, "unreadable_document")]
    [InlineData(500, "ocr_unavailable")]
    public async Task test_api_e2e_when_ocr_rejects_request_marks_job_failed_without_retry(
        int ocrStatusCode,
        string expectedErrorCode)
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(new FakeOcrResponse(
            StatusCode: ocrStatusCode,
            Body: "{\"error\":\"rejected\"}"));

        var directory = Directory.CreateTempSubdirectory("slopworks-p6-terminal-");
        try
        {
            // Arrange
            await using var factory = new OcrFactory(directory.FullName, server.BaseUri);
            var client = factory.CreateClient();

            // Act
            using var created = await PostJobAsync(client, Pdf, "p6-e2e-terminal");
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var location = created.Headers.Location
                ?? throw new InvalidOperationException("Missing Location header.");

            using var terminal = await WaitForTerminalAsync(client, location);

            // Assert
            var job = terminal.RootElement;
            Assert.Equal("failed", job.GetProperty("status").GetString());
            Assert.False(job.TryGetProperty("result", out _));

            var error = job.GetProperty("error");
            Assert.Equal(expectedErrorCode, error.GetProperty("code").GetString());
            Assert.Single(server.Requests);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<HttpResponseMessage> PostJobAsync(
        HttpClient client,
        byte[] pdf,
        string key)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(pdf);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf");
        form.Add(
            new StringContent("{\"language\":\"ru\"}", Encoding.UTF8, "application/json"),
            "parameters");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs") { Content = form };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> WaitForTerminalAsync(HttpClient client, Uri location)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync(location);
            response.EnsureSuccessStatusCode();
            var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var status = document.RootElement.GetProperty("status").GetString();
            if (status is "done" or "failed")
            {
                return document;
            }

            document.Dispose();
            await Task.Delay(20);
        }

        throw new TimeoutException($"Job {location} did not reach a terminal state.");
    }

    private sealed class OcrFactory(string directory, Uri ocrBaseUri) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:ConnectionString",
                $"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Upload:MaxRequestBodyBytes", "1048576");
            builder.UseSetting("Worker:PollIntervalMs", "10");
            builder.UseSetting("Worker:Enabled", "true");
            builder.UseSetting("Ocr:BaseUrl", ocrBaseUri.ToString().TrimEnd('/'));
            builder.UseSetting("Ocr:AttemptTimeoutMs", "5000");
            builder.UseSetting("Ocr:TotalTimeoutMs", "15000");
            builder.UseSetting("Ocr:MaxRetries", "1");
            builder.UseSetting("Ocr:RetryDelayMs", "0");
        }
    }
}
