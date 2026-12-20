using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TeamSlopworks.TestSupport;
using Xunit.Abstractions;

namespace TeamSlopworks.Api.Tests;

public sealed class OcrFailureInvestigationTests(ITestOutputHelper output)
{
    private const string CorrelationHeader = "X-Correlation-Id";
    private const string ArtificialSecret = "INVESTIGATION_SECRET_DO_NOT_LOG";
    private const string DocumentText = "SYNTHETIC_INVESTIGATION_PDF_DO_NOT_LOG";

    private static readonly byte[] Pdf = CreatePdf();

    [Fact]
    public async Task OcrTimeout_LogsBothAttemptsAndCorrelatesTheFailedJob()
    {
        await using var server = new FakeOcrServer();
        server.SetDefaultResponse(new FakeOcrResponse(DelayBeforeHeaders: TimeSpan.FromMilliseconds(1500)));
        using var logs = new CaptureProvider();
        var outgoingIds = new ConcurrentQueue<string[]>();
        var directory = Directory.CreateTempSubdirectory("slopworks-p7-investigation-");

        try
        {
            await using var factory = new InvestigationFactory(directory.FullName, server.BaseUri, logs, outgoingIds);
            using var client = factory.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var form = new MultipartFormDataContent();
            using var file = new ByteArrayContent(Pdf);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "investigation.pdf");
            form.Add(new StringContent("""{"language":"ru"}""", Encoding.UTF8, "application/json"), "parameters");
            using var post = new HttpRequestMessage(HttpMethod.Post, "/jobs") { Content = form };
            post.Headers.Add("Idempotency-Key", "p7-ocr-investigation");
            post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ArtificialSecret);

            using var created = await client.SendAsync(post, deadline.Token);
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var c1 = Assert.Single(created.Headers.GetValues(CorrelationHeader));
            Assert.True(Guid.TryParseExact(c1, "N", out _));
            var location = Assert.IsType<Uri>(created.Headers.Location, exactMatch: false);
            var jobId = Guid.Parse(location.OriginalString.Split('/')[^1]);

            // The worker logs job.fail after persisting the terminal state.
            await logs.JobFailed.Task.WaitAsync(deadline.Token);
            using var terminal = await client.GetAsync(location, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, terminal.StatusCode);
            var c2 = Assert.Single(terminal.Headers.GetValues(CorrelationHeader));
            Assert.True(Guid.TryParseExact(c2, "N", out _));
            Assert.NotEqual(c1, c2);

            using var body = JsonDocument.Parse(await terminal.Content.ReadAsStringAsync(deadline.Token));
            var job = body.RootElement;
            Assert.Equal(jobId, job.GetProperty("id").GetGuid());
            Assert.Equal("failed", job.GetProperty("status").GetString());
            Assert.Equal("ocr_timeout", job.GetProperty("error").GetProperty("code").GetString());
            Assert.False(job.TryGetProperty("result", out _));

            Assert.Equal(2, server.Requests.Count);
            Assert.All(server.Requests, request => Assert.Equal(Pdf, request.BodyBytes));
            Assert.Equal(2, outgoingIds.Count);
            Assert.All(outgoingIds, values => Assert.Equal(c1, Assert.Single(values)));

            var entries = logs.Entries.ToArray();
            var captured = JsonSerializer.Serialize(entries);
            Assert.False(captured.Contains(ArtificialSecret, StringComparison.Ordinal), "The logs contain the test token.");
            Assert.False(captured.Contains(DocumentText, StringComparison.Ordinal), "The logs contain the test PDF text.");
            var encodedPdf = JsonEncodedText.Encode(Convert.ToBase64String(Pdf)).ToString();
            Assert.False(captured.Contains(encodedPdf, StringComparison.Ordinal), "The logs contain the encoded test PDF.");

            var chain = entries.Where(entry => Equals(entry.Fields.GetValueOrDefault("job_id"), jobId)).ToArray();
            var create = Assert.Single(chain, entry => Equals(entry.Fields.GetValueOrDefault("operation"), "job.create"));
            AssertEvent(create, "job.create", "created", c1);
            // The worker can claim the job as soon as its creation is committed.
            Assert.Collection(chain.Where(entry => !ReferenceEquals(entry, create)),
                entry => AssertEvent(entry, "job.start", "started", c1, creationId: c1),
                entry => AssertEvent(entry, "ocr.recognize", "failed", c1, creationId: c1, errorCode: "ocr_timeout"),
                entry => AssertEvent(entry, "ocr.recognize", "failed", c1, creationId: c1, errorCode: "ocr_timeout"),
                entry => AssertEvent(entry, "job.fail", "failed", c1, creationId: c1, errorCode: "ocr_timeout"),
                entry => AssertEvent(entry, "job.get", "failed", c2));

            foreach (var entry in chain)
            {
                var safeFields = new Dictionary<string, object?>
                {
                    ["timestamp"] = entry.Timestamp,
                    ["level"] = entry.Level.ToString(),
                    ["operation"] = entry.Fields["operation"],
                    ["job_id"] = entry.Fields["job_id"],
                    ["correlation_id"] = entry.Fields["correlation_id"],
                    ["outcome"] = entry.Fields["outcome"]
                };
                foreach (var field in new[] { "creation_correlation_id", "error_code" })
                {
                    if (entry.Fields.TryGetValue(field, out var value))
                    {
                        safeFields.Add(field, value);
                    }
                }

                output.WriteLine(JsonSerializer.Serialize(safeFields));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static byte[] CreatePdf()
    {
        var stream = $"BT /F1 12 Tf 12 60 Td ({DocumentText}) Tj ET\n";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 360 100] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            string.Create(CultureInfo.InvariantCulture, $"<< /Length {stream.Length} >>\nstream\n{stream}endstream")
        ];
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        foreach (var value in objects)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{offsets.Count} 0 obj\n{value}\nendobj\n");
        }

        var xref = pdf.Length;
        var count = objects.Length + 1;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {count}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static void AssertEvent(
        LogEntry entry, string operation, string outcome, string correlationId,
        string? creationId = null, string? errorCode = null)
    {
        Assert.Equal(operation, entry.Fields.GetValueOrDefault("operation"));
        Assert.Equal(outcome, entry.Fields.GetValueOrDefault("outcome"));
        Assert.Equal(correlationId, entry.Fields.GetValueOrDefault("correlation_id"));
        Assert.Equal(creationId, entry.Fields.GetValueOrDefault("creation_correlation_id"));
        Assert.Equal(errorCode, entry.Fields.GetValueOrDefault("error_code"));
    }

    private sealed class InvestigationFactory(
        string directory, Uri ocrUri, CaptureProvider logs, ConcurrentQueue<string[]> outgoingIds)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:Provider", "Sqlite");
            builder.UseSetting("Storage:ConnectionString", $"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Worker:Enabled", "true");
            builder.UseSetting("Worker:PollIntervalMs", "10");
            builder.UseSetting("Ocr:BaseUrl", ocrUri.AbsoluteUri);
            builder.UseSetting("Ocr:AttemptTimeoutMs", "200");
            builder.UseSetting("Ocr:TotalTimeoutMs", "900");
            builder.UseSetting("Ocr:MaxRetries", "1");
            builder.UseSetting("Ocr:RetryDelayMs", "0");
            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(logs);
            });
            builder.ConfigureTestServices(services =>
                services.Replace(ServiceDescriptor.Singleton<HttpClient>(_ => new HttpClient(new ObserveOcrHeaders(outgoingIds)))));
        }
    }

    // FakeOcrServer records the body but does not expose arbitrary request headers.
    // Observe the header just before the real HTTP transport sends the request.
    private sealed class ObserveOcrHeaders(ConcurrentQueue<string[]> outgoingIds)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            outgoingIds.Enqueue(request.Headers.TryGetValues(CorrelationHeader, out var values) ? values.ToArray() : []);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed record LogEntry(
        DateTimeOffset Timestamp, LogLevel Level, string Message, string? Exception,
        IReadOnlyDictionary<string, object?> Fields, IReadOnlyList<object?> Scopes);

    private sealed class CaptureProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();

        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public TaskCompletionSource JobFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(CaptureProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
                provider._scopeProvider.Push(state);

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? new Dictionary<string, object?>(pairs)
                    : new Dictionary<string, object?> { ["state"] = state?.ToString() };
                var scopes = new List<object?>();
                provider._scopeProvider.ForEachScope((scope, entries) => entries.Add(
                    scope is IEnumerable<KeyValuePair<string, object?>> values
                        ? new Dictionary<string, object?>(values)
                        : scope?.ToString()), scopes);
                provider.Entries.Enqueue(new LogEntry(
                    DateTimeOffset.UtcNow, logLevel, formatter(state, exception), exception?.ToString(), fields, scopes));

                if (Equals(fields.GetValueOrDefault("operation"), "job.fail"))
                {
                    provider.JobFailed.TrySetResult();
                }
            }
        }
    }
}
