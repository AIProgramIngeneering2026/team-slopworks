using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using TeamSlopworks.TestSupport;

namespace TeamSlopworks.Api.Tests;

public sealed class JobLoggingAndCorrelationTests
{
    private const string CorrelationHeader = "X-Correlation-Id";
    private const string ArtificialSecret = "SLOPWORKS_TEST_SECRET_9f8e7d6c5b4a";
    private const string DocumentBody = "PRIVATE_PDF_CONTENT_DO_NOT_LOG_42";

    [Theory]
    [InlineData(200, "done", null)]
    [InlineData(422, "failed", "unreadable_document")]
    [InlineData(500, "failed", "ocr_unavailable")]
    public async Task JobEvents_LinkCreateWorkerAndGetWithoutLoggingSecrets(
        int ocrStatus, string outcome, string? errorCode)
    {
        await using var server = new FakeOcrServer();
        var body = ocrStatus == 200
            ? JsonSerializer.Serialize(new { status = "ok", language = "ru", text = $"{DocumentBody} {ArtificialSecret}", pageCount = 1 })
            : $"Password={ArtificialSecret}; {DocumentBody}";
        server.SetDefaultResponse(new FakeOcrResponse(StatusCode: ocrStatus, Body: body));

        using var logs = new CaptureProvider();
        var directory = Directory.CreateTempSubdirectory("slopworks-p7-logs-");
        try
        {
            await using var factory = new LoggingFactory(directory.FullName, server.BaseUri, logs);
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/jobs?token={ArtificialSecret}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ArtificialSecret);
            request.Headers.Add("X-Api-Key", ArtificialSecret);
            request.Headers.Add("Cookie", $"session={ArtificialSecret}");
            request.Headers.Add("Idempotency-Key", "p7-event-test");
            using var form = new MultipartFormDataContent();
            using var file = new ByteArrayContent(Encoding.UTF8.GetBytes($"%PDF-1.7\n({DocumentBody} {ArtificialSecret})"));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "scan.pdf");
            form.Add(new StringContent("""{"language":"ru"}""", Encoding.UTF8, "application/json"), "parameters");
            request.Content = form;

            using var created = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var c1 = Assert.Single(created.Headers.GetValues(CorrelationHeader));
            Assert.True(Guid.TryParseExact(c1, "N", out _));
            var location = Assert.IsType<Uri>(created.Headers.Location, exactMatch: false);
            var jobId = Guid.Parse(location.OriginalString.Split('/')[^1]);

            var (c2, status) = await WaitForTerminalAsync(client, location);
            Assert.Equal(outcome, status);
            Assert.True(Guid.TryParseExact(c2, "N", out _));
            Assert.NotEqual(c1, c2);

            var terminalOperation = outcome == "done" ? "job.complete" : "job.fail";
            var terminal = await WaitForEventAsync(logs, entry => entry.Matches(terminalOperation, jobId));
            var create = Assert.Single(logs.Entries, entry => entry.Matches("job.create", jobId));
            Assert.Equal(c1, create.State["correlation_id"]);
            Assert.Equal("created", create.State["outcome"]);

            var start = Assert.Single(logs.Entries, entry => entry.Matches("job.start", jobId));
            Assert.Equal(LogLevel.Information, start.Level);
            Assert.NotEqual(default, start.TimestampUtc);
            Assert.Equal("started", start.State["outcome"]);
            var ocr = Assert.Single(logs.Entries, entry => entry.Matches("ocr.recognize", jobId));
            Assert.Equal(ocrStatus, ocr.State["http_status"]);
            Assert.Equal(outcome == "done" ? "succeeded" : "failed", ocr.State["outcome"]);
            foreach (var background in new[] { start, ocr, terminal })
            {
                Assert.Equal(c1, background.State["correlation_id"]);
                Assert.Equal(c1, background.State["creation_correlation_id"]);
            }

            Assert.Equal(outcome, terminal.State["outcome"]);
            Assert.Equal(outcome == "done" ? LogLevel.Information : LogLevel.Warning, terminal.Level);
            if (errorCode is not null)
            {
                Assert.Equal(errorCode, terminal.State["error_code"]);
            }

            var get = Assert.Single(logs.Entries, entry =>
                entry.Matches("job.get", jobId) && Equals(entry.State["correlation_id"], c2));
            Assert.Equal(outcome, get.State["outcome"]);
            var httpGet = await WaitForEventAsync(logs, entry =>
                entry.HasOperation("http.request") && Equals(entry.State["correlation_id"], c2));
            Assert.Equal(200, httpGet.State["http_status"]);
            Assert.Equal("GET", httpGet.State["http_method"]);
            Assert.Contains(httpGet.Scopes, scope => scope is IReadOnlyDictionary<string, object?> fields &&
                                                    Equals(fields.GetValueOrDefault("correlation_id"), c2));

            var allLogs = JsonSerializer.Serialize(logs.Entries.ToArray());
            Assert.DoesNotContain(ArtificialSecret, allLogs, StringComparison.Ordinal);
            Assert.DoesNotContain(DocumentBody, allLogs, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("client-42.trace_1", true)]
    [InlineData("with spaces", false)]
    [InlineData("ghp_artificial_test_token", false)]
    [InlineData("one,two", false)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    public async Task ErrorResponses_StillReturnValidatedCorrelationHeader(string supplied, bool accepted)
    {
        using var logs = new CaptureProvider();
        var directory = Directory.CreateTempSubdirectory("slopworks-p7-header-");
        try
        {
            await using var factory = new LoggingFactory(directory.FullName, null, logs);
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/unknown-route?key={ArtificialSecret}");
            request.Headers.TryAddWithoutValidation(CorrelationHeader, supplied);

            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var id = Assert.Single(response.Headers.GetValues(CorrelationHeader));
            if (accepted)
            {
                Assert.Equal(supplied, id);
            }
            else
            {
                Assert.True(Guid.TryParseExact(id, "N", out _));
            }

            using var badRequest = await client.PostAsync("/jobs", content: null);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, badRequest.StatusCode);
            var badId = Assert.Single(badRequest.Headers.GetValues(CorrelationHeader));
            Assert.True(Guid.TryParseExact(badId, "N", out _));
            Assert.NotEqual(id, badId);

            var httpError = await WaitForEventAsync(logs, entry =>
                entry.HasOperation("http.request") && Equals(entry.State["correlation_id"], id));
            Assert.Equal(404, httpError.State["http_status"]);
            Assert.Equal("(unmatched)", httpError.State["http_path"]);
            var allLogs = JsonSerializer.Serialize(logs.Entries.ToArray());
            Assert.DoesNotContain(ArtificialSecret, allLogs, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<(string CorrelationId, string Status)> WaitForTerminalAsync(HttpClient client, Uri location)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            using var response = await client.GetAsync(location, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var status = json.RootElement.GetProperty("status").GetString();
            if (status is "done" or "failed")
            {
                return (Assert.Single(response.Headers.GetValues(CorrelationHeader)), status);
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<LogEntry> WaitForEventAsync(CaptureProvider logs, Func<LogEntry, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var entry = logs.Entries.FirstOrDefault(predicate);
            if (entry is not null)
            {
                return entry;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class LoggingFactory(string directory, Uri? ocrUri, CaptureProvider logs) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:ConnectionString", $"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Worker:PollIntervalMs", "10");
            if (ocrUri is not null)
            {
                builder.UseSetting("Ocr:BaseUrl", ocrUri.ToString().TrimEnd('/'));
            }

            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(logs);
            });
        }
    }

    private sealed record LogEntry(
        DateTimeOffset TimestampUtc,
        LogLevel Level,
        string Message,
        string? Exception,
        IReadOnlyDictionary<string, object?> State,
        IReadOnlyList<object?> Scopes)
    {
        public bool HasOperation(string operation) => Equals(State.GetValueOrDefault("operation"), operation);

        public bool Matches(string operation, Guid jobId) =>
            HasOperation(operation) && Equals(State.GetValueOrDefault("job_id"), jobId);
    }

    private sealed class CaptureProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();

        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

        public void Dispose()
        {
        }

        private static object? Snapshot(object? value) =>
            value is IEnumerable<KeyValuePair<string, object?>> fields
                ? new Dictionary<string, object?>(fields)
                : value?.ToString();

        private sealed class CaptureLogger(CaptureProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
                provider._scopeProvider.Push(state);

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var scopes = new List<object?>();
                provider._scopeProvider.ForEachScope((scope, entries) => entries.Add(Snapshot(scope)), scopes);
                var fields = Snapshot(state) as IReadOnlyDictionary<string, object?> ??
                    new Dictionary<string, object?> { ["state"] = state?.ToString() };
                provider.Entries.Enqueue(new LogEntry(
                    DateTimeOffset.UtcNow, logLevel, formatter(state, exception), exception?.ToString(), fields, scopes));
            }
        }
    }
}
