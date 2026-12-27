using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TeamSlopworks.Application.Analysis;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.TestSupport;
using Xunit.Abstractions;

namespace TeamSlopworks.Api.Tests;

public sealed class JobAnalysisLoggingTests(ITestOutputHelper output)
{
    private const string CorrelationHeader = "X-Correlation-Id";
    private const string Secret = "P8_ARTIFICIAL_SECRET_7a6b5c4d3e2f";
    private const string PdfBody = "CONFIDENTIAL_USER_DOCUMENT_BODY_P8_999";

    private static readonly JsonSerializerOptions JsonlOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [Fact]
    public async Task AnalysisAndDecision_LogsShareJobAndSuggestionIdsWithDistinctCorrelationIds_WithoutSecrets()
    {
        await using var ocr = new FakeOcrServer();
        ocr.SetDefaultResponse(new FakeOcrResponse(
            StatusCode: 200,
            Body: JsonSerializer.Serialize(new
            {
                status = "ok",
                language = "ru",
                text = $"{PdfBody} {Secret}",
                pageCount = 1
            })));

        using var logs = new CaptureProvider();
        var directory = Directory.CreateTempSubdirectory("slopworks-p8-analysis-logs-");
        try
        {
            await using var factory = new AnalysisLoggingFactory(directory.FullName, ocr.BaseUri, logs, responder: null);
            using var client = factory.CreateClient();
            var jobId = await CreateDoneJobAsync(client, "p8-logging-happy-path");

            using var analysisRequest = new HttpRequestMessage(HttpMethod.Post, $"/jobs/{jobId:D}/analysis");
            analysisRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
            using var analysisResponse = await client.SendAsync(analysisRequest);
            Assert.Equal(HttpStatusCode.Created, analysisResponse.StatusCode);
            var correlationAnalysis = Assert.Single(analysisResponse.Headers.GetValues(CorrelationHeader));
            using var analysisJson = JsonDocument.Parse(await analysisResponse.Content.ReadAsStringAsync());
            var suggestionId = analysisJson.RootElement.GetProperty("suggestionId").GetGuid();

            using var decisionRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"/jobs/{jobId:D}/suggestions/{suggestionId:D}/decision")
            {
                Content = JsonContent.Create(new { choice = "accept", comment = "Проверено дежурным" })
            };
            decisionRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
            using var decisionResponse = await client.SendAsync(decisionRequest);
            Assert.Equal(HttpStatusCode.OK, decisionResponse.StatusCode);
            var correlationDecision = Assert.Single(decisionResponse.Headers.GetValues(CorrelationHeader));

            Assert.NotEqual(correlationAnalysis, correlationDecision);

            var analysisEvent = await WaitForEventAsync(logs, entry =>
                entry.Matches("job.analysis", jobId) &&
                Equals(entry.State.GetValueOrDefault("correlation_id"), correlationAnalysis));
            Assert.Equal(LogLevel.Information, analysisEvent.Level);
            Assert.Equal(suggestionId, analysisEvent.State.GetValueOrDefault("suggestion_id"));
            Assert.Equal("created", analysisEvent.State.GetValueOrDefault("outcome"));

            var decisionEvent = await WaitForEventAsync(logs, entry =>
                entry.Matches("job.decision", jobId) &&
                Equals(entry.State.GetValueOrDefault("correlation_id"), correlationDecision));
            Assert.Equal(LogLevel.Information, decisionEvent.Level);
            Assert.Equal(suggestionId, decisionEvent.State.GetValueOrDefault("suggestion_id"));
            Assert.Equal("accept", decisionEvent.State.GetValueOrDefault("choice"));
            Assert.Equal("decided", decisionEvent.State.GetValueOrDefault("outcome"));

            output.WriteLine(ToJsonl(analysisEvent));
            output.WriteLine(ToJsonl(decisionEvent));

            AssertNoLeaks(logs);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AnalysisValidationRejection_LogsWarningWithReasonAndNoSecrets()
    {
        await using var ocr = new FakeOcrServer();
        ocr.SetDefaultResponse(new FakeOcrResponse(
            StatusCode: 200,
            Body: JsonSerializer.Serialize(new
            {
                status = "ok",
                language = "ru",
                text = $"{PdfBody} {Secret}",
                pageCount = 1
            })));

        using var logs = new CaptureProvider();
        var directory = Directory.CreateTempSubdirectory("slopworks-p8-rejection-logs-");
        try
        {
            IJobAdvisorResponder invalidResponder = new InvalidAdvisorResponder();
            await using var factory = new AnalysisLoggingFactory(
                directory.FullName, ocr.BaseUri, logs, invalidResponder);
            using var client = factory.CreateClient();
            var jobId = await CreateDoneJobAsync(client, "p8-logging-rejection");

            using var analysisRequest = new HttpRequestMessage(HttpMethod.Post, $"/jobs/{jobId:D}/analysis");
            analysisRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
            using var analysisResponse = await client.SendAsync(analysisRequest);
            Assert.Equal(HttpStatusCode.BadGateway, analysisResponse.StatusCode);
            var correlationReject = Assert.Single(analysisResponse.Headers.GetValues(CorrelationHeader));
            using var problem = JsonDocument.Parse(await analysisResponse.Content.ReadAsStringAsync());
            Assert.Equal("agent_invalid_response", problem.RootElement.GetProperty("code").GetString());

            var rejectedEvent = await WaitForEventAsync(logs, entry =>
                entry.Matches("job.analysis", jobId) &&
                Equals(entry.State.GetValueOrDefault("correlation_id"), correlationReject));
            Assert.Equal(LogLevel.Warning, rejectedEvent.Level);
            Assert.Equal("rejected", rejectedEvent.State.GetValueOrDefault("outcome"));
            Assert.Equal("agent_invalid_response", rejectedEvent.State.GetValueOrDefault("error_code"));
            var reason = Assert.IsType<string>(rejectedEvent.State.GetValueOrDefault("reason"));
            Assert.False(string.IsNullOrWhiteSpace(reason));
            Assert.DoesNotContain(Secret, reason, StringComparison.Ordinal);
            Assert.DoesNotContain(PdfBody, reason, StringComparison.Ordinal);

            output.WriteLine(ToJsonl(rejectedEvent));

            AssertNoLeaks(logs);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<Guid> CreateDoneJobAsync(HttpClient client, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(Encoding.UTF8.GetBytes($"%PDF-1.7\n({PdfBody} {Secret})"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf");
        form.Add(new StringContent("""{"language":"ru"}""", Encoding.UTF8, "application/json"), "parameters");
        request.Content = form;

        using var created = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var location = Assert.IsType<Uri>(created.Headers.Location, exactMatch: false);
        var jobId = Guid.Parse(location.OriginalString.Split('/')[^1]);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            using var statusResponse = await client.GetAsync(location, timeout.Token);
            statusResponse.EnsureSuccessStatusCode();
            using var statusJson = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync(timeout.Token));
            if (Equals(statusJson.RootElement.GetProperty("status").GetString(), "done"))
            {
                return jobId;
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

    private static void AssertNoLeaks(CaptureProvider logs)
    {
        var snapshot = JsonSerializer.Serialize(logs.Entries.ToArray());
        Assert.DoesNotContain(Secret, snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(PdfBody, snapshot, StringComparison.Ordinal);
        foreach (var entry in logs.Entries)
        {
            Assert.DoesNotContain(Secret, entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(PdfBody, entry.Message, StringComparison.Ordinal);
        }
    }

    private static string ToJsonl(LogEntry entry)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["level"] = entry.Level.ToString().ToLowerInvariant()
        };
        foreach (var key in new[]
                 {
                     "operation", "job_id", "suggestion_id", "correlation_id",
                     "choice", "outcome", "error_code", "reason"
                 })
        {
            if (entry.State.TryGetValue(key, out var value) && value is not null)
            {
                payload[key] = value;
            }
        }

        return JsonSerializer.Serialize(payload, JsonlOptions);
    }

    private sealed class InvalidAdvisorResponder : IJobAdvisorResponder
    {
        public Task<ToolResult<string>> RespondAsync(JobAnalysisToolInput input, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            const string invalidJson =
                """{"action":"accept_result","reason":"ok","evidence":[{"field":"status","value":"done"}],"confidence":0.9,"decision":"accept"}""";
            return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success(invalidJson));
        }
    }

    private sealed class AnalysisLoggingFactory(
        string directory,
        Uri ocrUri,
        CaptureProvider logs,
        IJobAdvisorResponder? responder) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:ConnectionString", $"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Worker:PollIntervalMs", "10");
            builder.UseSetting("Ocr:BaseUrl", ocrUri.ToString().TrimEnd('/'));

            if (responder is not null)
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IJobAdvisorResponder>();
                    services.AddSingleton(responder);
                });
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
