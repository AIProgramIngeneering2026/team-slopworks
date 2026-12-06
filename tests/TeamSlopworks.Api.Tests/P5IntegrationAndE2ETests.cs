using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Api.Tests;

public sealed class P5IntegrationAndE2ETests
{
    private static readonly byte[] Pdf = "%PDF-1.7\n(x)"u8.ToArray();

    [Fact]
    public async Task test_api_e2e_when_valid_pdf_uploaded_transitions_created_to_done_and_persists_result()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-p5-e2e-");
        try
        {
            // Arrange
            var adapter = new RecordingOcrAdapter("Тестовый документ OCR");
            await using var factory = new WorkerFactory(directory.FullName, adapter);
            var client = factory.CreateClient();

            // Act
            using var created = await PostJobAsync(
                client,
                Pdf,
                "p5-e2e-happy",
                """{"language":"en"}""");

            // Assert
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            Assert.NotNull(created.Headers.RetryAfter);
            var location = created.Headers.Location
                ?? throw new InvalidOperationException("Missing Location header.");
            var id = await ReadJobIdAsync(created);
            Assert.EndsWith($"/jobs/{id:D}", location.ToString(), StringComparison.Ordinal);

            using (var createdDocument = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
            {
                Assert.Equal("created", createdDocument.RootElement.GetProperty("status").GetString());
            }

            using (var terminal = await WaitForTerminalAsync(client, location))
            {
                var job = terminal.RootElement;
                Assert.Equal(id, job.GetProperty("id").GetGuid());
                Assert.Equal("done", job.GetProperty("status").GetString());
                Assert.False(job.TryGetProperty("error", out _));

                var result = job.GetProperty("result");
                Assert.Equal("Тестовый документ OCR", result.GetProperty("text").GetString());
                Assert.Equal(3L, result.GetProperty("wordCount").GetInt64());
                Assert.Equal(21L, result.GetProperty("characterCount").GetInt64());
            }

            using (var final = await client.GetAsync(location))
            {
                Assert.Null(final.Headers.RetryAfter);
            }

            Assert.Equal(new[] { "en" }, adapter.Languages);

            await using var scope = factory.Services.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await dbContext.Jobs
                .AsNoTracking()
                .SingleAsync(entry => entry.Id == id);
            Assert.Equal("Done", stored.Status);
            Assert.Equal("Тестовый документ OCR", stored.ResultText);
            Assert.Equal(3L, stored.ResultWordCount);
            Assert.Equal(21L, stored.ResultCharacterCount);

            var history = await dbContext.JobStatusHistory
                .AsNoTracking()
                .Where(entry => entry.JobId == id)
                .OrderBy(entry => entry.Id)
                .Select(entry => entry.ToStatus)
                .ToListAsync();
            Assert.Equal(new[] { "Created", "Running", "Done" }, history);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task test_api_e2e_when_ocr_times_out_twice_marks_job_failed_with_504_problem_details()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-p5-timeout-");
        try
        {
            // Arrange
            var adapter = new TimeoutOcrAdapter();
            await using var factory = new WorkerFactory(directory.FullName, adapter);
            var client = factory.CreateClient();

            // Act
            using var created = await PostJobAsync(client, Pdf, "p5-e2e-timeout");
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var location = created.Headers.Location
                ?? throw new InvalidOperationException("Missing Location header.");
            var id = await ReadJobIdAsync(created);

            using var terminal = await WaitForTerminalAsync(client, location);

            // Assert
            var job = terminal.RootElement;
            Assert.Equal(id, job.GetProperty("id").GetGuid());
            Assert.Equal("failed", job.GetProperty("status").GetString());
            Assert.Equal(2, adapter.CallCount);
            Assert.False(job.TryGetProperty("result", out _));

            var error = job.GetProperty("error");
            Assert.Equal("ocr_timeout", error.GetProperty("code").GetString());
            Assert.Equal(504, error.GetProperty("status").GetInt32());
            Assert.Equal($"/jobs/{id:D}", error.GetProperty("instance").GetString());

            using var final = await client.GetAsync(location);
            Assert.Null(final.Headers.RetryAfter);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task test_api_idempotency_when_same_key_and_same_body_returns_200_without_second_job()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-p5-idem-same-");
        try
        {
            // Arrange
            await using var factory = new WorkerFactory(
                directory.FullName,
                new RecordingOcrAdapter("unused"),
                workerEnabled: false);
            var client = factory.CreateClient();

            // Act
            Guid id;
            using (var first = await PostJobAsync(client, Pdf, "p5-idem-same"))
            {
                Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
                id = await ReadJobIdAsync(first);
            }

            using var second = await PostJobAsync(
                client,
                Pdf,
                "p5-idem-same",
                """{"language":"ru"}""");

            // Assert
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal(id, await ReadJobIdAsync(second));

            await using var scope = factory.Services.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await dbContext.Jobs.CountAsync());
            Assert.Equal(1, await dbContext.IdempotencyRecords.CountAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task test_api_idempotency_when_same_key_and_different_body_returns_409_problem_details()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-p5-idem-conflict-");
        try
        {
            // Arrange
            await using var factory = new WorkerFactory(
                directory.FullName,
                new RecordingOcrAdapter("unused"),
                workerEnabled: false);
            var client = factory.CreateClient();

            Guid id;
            string requestHash;
            using (var first = await PostJobAsync(
                client,
                Pdf,
                "p5-idem-conflict",
                """{"language":"ru"}"""))
            {
                Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
                id = await ReadJobIdAsync(first);
            }

            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                requestHash = (await dbContext.Jobs
                    .AsNoTracking()
                    .SingleAsync(entry => entry.Id == id)).RequestHash;
            }

            var otherPdf = "%PDF-1.7\n(different)"u8.ToArray();

            // Act
            using var differentFile = await PostJobAsync(
                client,
                otherPdf,
                "p5-idem-conflict",
                """{"language":"ru"}""");
            using var differentParameters = await PostJobAsync(
                client,
                Pdf,
                "p5-idem-conflict",
                """{"language":"en"}""");

            // Assert
            await AssertIdempotencyConflictAsync(differentFile, "/jobs");
            await AssertIdempotencyConflictAsync(differentParameters, "/jobs");

            await using var verifyScope = factory.Services.CreateAsyncScope();
            var verifyContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var jobs = await verifyContext.Jobs.AsNoTracking().ToListAsync();
            var job = Assert.Single(jobs);
            Assert.Equal(id, job.Id);
            Assert.Equal(requestHash, job.RequestHash);
            Assert.Equal("p5-idem-conflict", job.IdempotencyKey);
            Assert.Equal(1, await verifyContext.IdempotencyRecords.CountAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("invalid-id")]
    [InlineData("not-found")]
    [InlineData("unsupported-media-type")]
    [InlineData("unsupported-file-format")]
    [InlineData("invalid-parameters")]
    public async Task test_api_errors_when_invalid_request_returns_uniform_problem_details_and_expected_status(
        string scenario)
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-p5-errors-");
        try
        {
            // Arrange
            await using var factory = new WorkerFactory(
                directory.FullName,
                new RecordingOcrAdapter("unused"),
                workerEnabled: false);
            var client = factory.CreateClient();

            HttpResponseMessage response;
            int expectedStatus;
            string expectedCode;
            string expectedInstance;
            string? expectedField;

            switch (scenario)
            {
                case "invalid-id":
                    expectedStatus = 400;
                    expectedCode = "invalid_request";
                    expectedInstance = "/jobs/not-a-uuid";
                    expectedField = "id";
                    response = await client.GetAsync(expectedInstance);
                    break;

                case "not-found":
                    expectedStatus = 404;
                    expectedCode = "job_not_found";
                    expectedInstance = $"/jobs/{Guid.NewGuid():D}";
                    expectedField = null;
                    response = await client.GetAsync(expectedInstance);
                    break;

                case "unsupported-media-type":
                    expectedStatus = 415;
                    expectedCode = "unsupported_media_type";
                    expectedInstance = "/jobs";
                    expectedField = "body";
                    response = await PostJsonAsync(client, "p5-errors-media");
                    break;

                case "unsupported-file-format":
                    expectedStatus = 422;
                    expectedCode = "unsupported_file_format";
                    expectedInstance = "/jobs";
                    expectedField = "file";
                    response = await PostJobAsync(
                        client,
                        [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00],
                        "p5-errors-zip");
                    break;

                case "invalid-parameters":
                    expectedStatus = 422;
                    expectedCode = "invalid_parameters";
                    expectedInstance = "/jobs";
                    expectedField = "parameters.language";
                    response = await PostJobAsync(
                        client,
                        Pdf,
                        "p5-errors-parameters",
                        """{"language":"de"}""");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown scenario.");
            }

            // Act
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();

                // Assert
                Assert.Equal((HttpStatusCode)expectedStatus, response.StatusCode);
                Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

                using var document = JsonDocument.Parse(body);
                var problem = document.RootElement;

                Assert.Equal("about:blank", problem.GetProperty("type").GetString());
                Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("title").GetString()));
                Assert.Equal(expectedStatus, problem.GetProperty("status").GetInt32());
                Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
                Assert.Equal(expectedInstance, problem.GetProperty("instance").GetString());
                Assert.Equal(expectedCode, problem.GetProperty("code").GetString());

                var errors = problem.GetProperty("errors");
                Assert.Equal(JsonValueKind.Object, errors.ValueKind);
                if (expectedField is null)
                {
                    Assert.Empty(errors.EnumerateObject());
                }
                else
                {
                    Assert.True(errors.TryGetProperty(expectedField, out var messages));
                    Assert.NotEmpty(messages.EnumerateArray());
                }

                foreach (var forbidden in new[] { "StackTrace", "SELECT", "/etc/passwd" })
                {
                    Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static async Task AssertIdempotencyConflictAsync(
        HttpResponseMessage response,
        string expectedInstance)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var problem = document.RootElement;
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal(expectedInstance, problem.GetProperty("instance").GetString());
        Assert.Equal("idempotency_conflict", problem.GetProperty("code").GetString());

        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty("Idempotency-Key", out var messages));
        Assert.NotEmpty(messages.EnumerateArray());
    }

    private static async Task<HttpResponseMessage> PostJobAsync(
        HttpClient client,
        byte[] pdf,
        string key,
        string? parameters = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(pdf);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf");

        if (parameters is not null)
        {
            form.Add(new StringContent(parameters, Encoding.UTF8, "application/json"), "parameters");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs") { Content = form };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string key)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs") { Content = content };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<Guid> ReadJobIdAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("id").GetGuid();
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

    private sealed class RecordingOcrAdapter(string text) : IOcrAdapter
    {
        private readonly ConcurrentQueue<string> _languages = new();

        public string[] Languages => _languages.ToArray();

        public Task<ToolResult<string>> RecognizeAsync(
            Stream pdfStream,
            string language,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(pdfStream);
            _languages.Enqueue(language);
            return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success(text));
        }
    }

    private sealed class TimeoutOcrAdapter : IOcrAdapter
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<ToolResult<string>> RecognizeAsync(
            Stream pdfStream,
            string language,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(pdfStream);
            Interlocked.Increment(ref _callCount);
            return Task.FromResult<ToolResult<string>>(
                new ToolResult<string>.Failure(new ToolError("ocr_timeout", "OCR timed out")));
        }
    }

    private sealed class WorkerFactory(
        string directory,
        IOcrAdapter ocrAdapter,
        bool workerEnabled = true) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:ConnectionString",
                $"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Upload:MaxRequestBodyBytes", "1048576");
            builder.UseSetting("Worker:PollIntervalMs", "10");
            builder.UseSetting("Worker:Enabled", workerEnabled ? "true" : "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IOcrAdapter>();
                services.AddSingleton(ocrAdapter);
            });
        }
    }
}
