using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Infrastructure.Persistence;
using TeamSlopworks.Infrastructure.Persistence.Entities;

namespace TeamSlopworks.Api.Tests;

public sealed class EndToEndAndRestartTests
{
    private static readonly byte[] Pdf = "%PDF-1.7\n(x)"u8.ToArray();

    [Fact]
    public async Task HappyPath_PostThenPollGet_ReturnsDoneWithResult()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-e2e-");
        try
        {
            await using var factory = new WorkerFactory(directory.FullName, new FixedOcrAdapter("Привет мир"));
            var client = factory.CreateClient();

            using var created = await PostJobAsync(client, Pdf, "happy");
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var location = created.Headers.Location ?? throw new InvalidOperationException("Missing Location header.");
            var id = await ReadJobIdAsync(created);

            using var document = await WaitForTerminalAsync(client, location);
            var job = document.RootElement;
            Assert.Equal(id, job.GetProperty("id").GetGuid());
            Assert.Equal("done", job.GetProperty("status").GetString());

            using var final = await client.GetAsync(location);
            Assert.Null(final.Headers.RetryAfter);

            var result = job.GetProperty("result");
            Assert.Equal("Привет мир", result.GetProperty("text").GetString());
            Assert.Equal(2, result.GetProperty("wordCount").GetInt32());
            Assert.Equal(10, result.GetProperty("characterCount").GetInt32());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task JobAndIdempotency_SurviveServiceRestart()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-restart-");
        try
        {
            Guid id;
            await using (var first = new WorkerFactory(directory.FullName, new FixedOcrAdapter("Привет мир")))
            {
                var client = first.CreateClient();
                using var created = await PostJobAsync(client, Pdf, "restart");
                Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
                id = await ReadJobIdAsync(created);

                using var document = await WaitForTerminalAsync(client, JobLocation(id));
                Assert.Equal("done", document.RootElement.GetProperty("status").GetString());
            }

            await using (var second = new WorkerFactory(directory.FullName, new FixedOcrAdapter("Привет мир")))
            {
                var client = second.CreateClient();
                using var restored = await client.GetAsync(JobLocation(id));
                Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
                using var document = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
                var job = document.RootElement;
                Assert.Equal(id, job.GetProperty("id").GetGuid());
                Assert.Equal("done", job.GetProperty("status").GetString());
                var result = job.GetProperty("result");
                Assert.Equal("Привет мир", result.GetProperty("text").GetString());
                Assert.Equal(2, result.GetProperty("wordCount").GetInt32());
                Assert.Equal(10, result.GetProperty("characterCount").GetInt32());

                using var replay = await PostJobAsync(client, Pdf, "restart");
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal(id, await ReadJobIdAsync(replay));

                using var conflict = await PostJobAsync(client, "%PDF-1.7\nchanged"u8.ToArray(), "restart");
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartupRecovery_MarksInterruptedRunningJobAsFailed()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-recovery-");
        var id = Guid.NewGuid();
        try
        {
            await using (var seed = new WorkerFactory(
                directory.FullName, new FixedOcrAdapter("unused"), workerEnabled: false))
            {
                seed.CreateClient();

                await using var scope = seed.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTimeOffset.UtcNow;
                db.Jobs.Add(new JobEntity
                {
                    Id = id,
                    Status = "Running",
                    Language = "ru",
                    FilePath = "missing.pdf",
                    RequestHash = "seed",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                await db.SaveChangesAsync();
            }

            await using var restarted = new WorkerFactory(directory.FullName, new FixedOcrAdapter("unused"));
            var client = restarted.CreateClient();

            using var document = await WaitForTerminalAsync(client, JobLocation(id));
            var job = document.RootElement;
            Assert.Equal("failed", job.GetProperty("status").GetString());
            Assert.False(job.TryGetProperty("result", out _));
            var error = job.GetProperty("error");
            Assert.Equal("processing_interrupted", error.GetProperty("code").GetString());
            Assert.Equal(500, error.GetProperty("status").GetInt32());

            using var final = await client.GetAsync(JobLocation(id));
            Assert.Null(final.Headers.RetryAfter);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Uri JobLocation(Guid id) => new($"/jobs/{id:D}", UriKind.Relative);

    private static async Task<HttpResponseMessage> PostJobAsync(HttpClient client, byte[] pdf, string key)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(pdf);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs") { Content = form };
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
        var deadline = DateTime.UtcNow.AddSeconds(5);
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

    private sealed class FixedOcrAdapter(string text) : IOcrAdapter
    {
        public Task<ToolResult<string>> RecognizeAsync(
            Stream pdfStream,
            string language,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(pdfStream);
            return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success(text));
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
