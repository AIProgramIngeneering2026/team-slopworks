using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Api.Tests;

public sealed class JobsApiTests : IAsyncLifetime
{
    private const int MaxRequestBodyBytes = 1024;
    private static readonly byte[] Pdf = "%PDF-1.7\noriginal"u8.ToArray();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("slopworks-api-");
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _factory = new JobsApiFactory(_directory.FullName);
        _client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        _directory.Delete(recursive: true);
    }

    [Fact]
    public async Task PostJobs_ValidPdf_Returns202WithHeaders_AndGetReturnsCreated()
    {
        using var response = await PostJobAsync("create", Pdf);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = await AssertCreatedBodyAsync(response);
        Assert.Equal($"/jobs/{id:D}", response.Headers.Location?.OriginalString);
        Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);

        using var get = await _client.GetAsync(response.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), get.Headers.RetryAfter?.Delta);
        Assert.Equal(id, await AssertCreatedBodyAsync(get));

        using var uppercase = await _client.GetAsync($"/jobs/{id.ToString("D").ToUpperInvariant()}");
        Assert.Equal(HttpStatusCode.OK, uppercase.StatusCode);
        Assert.Equal(id, await AssertCreatedBodyAsync(uppercase));
    }

    [Fact]
    public async Task PostJobs_SameKeyAndPayload_Returns200SameJobId()
    {
        using var response = await PostJobAsync("replay", Pdf);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = await AssertCreatedBodyAsync(response);

        foreach (var parameters in new[] { "{}", """{"language":"ru"}""" })
        {
            using var replay = await PostJobAsync("replay", Pdf, parameters);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(response.Headers.Location, replay.Headers.Location);
            Assert.Null(replay.Headers.RetryAfter);
            Assert.Equal(id, await AssertCreatedBodyAsync(replay));
        }

        await AssertSingleJobAsync(id);
    }

    [Fact]
    public async Task PostJobs_SameKeyDifferentPayload_Returns409IdempotencyConflict()
    {
        using var first = await PostJobAsync("conflict", Pdf);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var id = await AssertCreatedBodyAsync(first);

        using var changedFile = await PostJobAsync("conflict", "%PDF-1.7\nchanged"u8.ToArray());
        await AssertProblemAsync(changedFile, HttpStatusCode.Conflict, "idempotency_conflict", "Idempotency-Key");
        using var changedLanguage = await PostJobAsync("conflict", Pdf, """{"language":"en"}""");
        await AssertProblemAsync(changedLanguage, HttpStatusCode.Conflict, "idempotency_conflict", "Idempotency-Key");

        using var replay = await PostJobAsync("conflict", Pdf);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(id, await AssertCreatedBodyAsync(replay));
        await AssertSingleJobAsync(id);
    }

    [Fact]
    public async Task ApiErrors_UniformProblemDetailsFormat()
    {
        using var invalidId = await _client.GetAsync("/jobs/not-a-uuid");
        await AssertProblemAsync(invalidId, HttpStatusCode.BadRequest, "invalid_request", "id");

        using var notFound = await _client.GetAsync($"/jobs/{Guid.NewGuid():D}");
        await AssertProblemAsync(notFound, HttpStatusCode.NotFound, "job_not_found");

        using var json = new StringContent("{}", Encoding.UTF8, "application/json");
        using var wrongMediaType = await _client.PostAsync("/jobs", json);
        await AssertProblemAsync(wrongMediaType, HttpStatusCode.UnsupportedMediaType, "unsupported_media_type", "body");

        using var missingKey = await PostJobAsync(null, Pdf);
        await AssertProblemAsync(missingKey, HttpStatusCode.UnprocessableEntity, "invalid_parameters", "Idempotency-Key");

        using var zip = await PostJobAsync("zip", [0x50, 0x4b, 0x03, 0x04]);
        await AssertProblemAsync(zip, HttpStatusCode.UnprocessableEntity, "unsupported_file_format", "file");

        using var oversized = await PostJobAsync("large", new byte[MaxRequestBodyBytes + 1]);
        await AssertProblemAsync(oversized, HttpStatusCode.RequestEntityTooLarge, "payload_too_large", "file");

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Jobs.AnyAsync());
        Assert.False(await db.IdempotencyRecords.AnyAsync());
        Assert.False(Directory.Exists(Path.Combine(_directory.FullName, "files")));
    }

    [Theory]
    [InlineData("N")]
    [InlineData("B")]
    [InlineData("P")]
    public async Task GetJobs_NonStandardUuid_Returns400(string format)
    {
        var id = Guid.NewGuid().ToString(format);
        using var response = await _client.GetAsync($"/jobs/{id}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request", document.RootElement.GetProperty("code").GetString());
        Assert.True(document.RootElement.GetProperty("errors").TryGetProperty("id", out _));
    }

    [Fact]
    public async Task PostJobs_ConcurrentSameKey_CreatesOneJob()
    {
        var requests = Enumerable.Range(0, 4).Select(_ => PostJobAsync("concurrent", Pdf));
        var responses = await Task.WhenAll(requests);
        try
        {
            var created = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Accepted);
            var id = await AssertCreatedBodyAsync(created);
            foreach (var replay in responses.Where(response => response != created))
            {
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal(id, await AssertCreatedBodyAsync(replay));
            }

            await AssertSingleJobAsync(id);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetJobs_TerminalJob_ReturnsOutcomeWithoutRetryAfter(bool failed)
    {
        using var created = await PostJobAsync("terminal", Pdf);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var id = await AssertCreatedBodyAsync(created);
        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var record = await repository.TryClaimNextCreatedJobAsync(CancellationToken.None);
        Assert.NotNull(record);
        record.Job.Start();
        if (failed)
        {
            record.Job.Fail(new JobFailure("ocr_timeout", "internal detail"));
        }
        else
        {
            record.Job.Complete(new JobResult("один два", 2, 8));
        }

        await repository.SaveJobOutcomeAsync(record, CancellationToken.None);

        using var get = await _client.GetAsync($"/jobs/{id:D}");
        using var replay = await PostJobAsync("terminal", Pdf);
        foreach (var response in new[] { get, replay })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(response.Headers.RetryAfter);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var job = document.RootElement;
            Assert.Equal(id, job.GetProperty("id").GetGuid());
            if (failed)
            {
                Assert.Equal("failed", job.GetProperty("status").GetString());
                Assert.False(job.TryGetProperty("result", out _));
                var error = job.GetProperty("error");
                Assert.Equal(504, error.GetProperty("status").GetInt32());
                Assert.Equal("ocr_timeout", error.GetProperty("code").GetString());
            }
            else
            {
                Assert.Equal("done", job.GetProperty("status").GetString());
                Assert.False(job.TryGetProperty("error", out _));
                var result = job.GetProperty("result");
                Assert.Equal("один два", result.GetProperty("text").GetString());
                Assert.Equal(2L, result.GetProperty("wordCount").GetInt64());
                Assert.Equal(8L, result.GetProperty("characterCount").GetInt64());
            }
        }
    }

    private async Task<HttpResponseMessage> PostJobAsync(string? key, byte[] bytes, string? parameters = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf");
        if (parameters is not null)
        {
            form.Add(new StringContent(parameters, Encoding.UTF8, "application/json"), "parameters");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs") { Content = form };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await _client.SendAsync(request);
    }

    private async Task AssertSingleJobAsync(Guid id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var job = await db.Jobs.SingleAsync();
        Assert.Equal(id, job.Id);
        Assert.Equal("ru", job.Language);
        Assert.Equal(id, (await db.IdempotencyRecords.SingleAsync()).JobId);

        var upload = Assert.Single(Directory.GetFiles(Path.Combine(_directory.FullName, "files")));
        Assert.Equal(job.FilePath, Path.GetFileName(upload));
        Assert.Equal(Pdf, await File.ReadAllBytesAsync(upload));
    }

    private static async Task<Guid> AssertCreatedBodyAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var job = document.RootElement;
        Assert.Equal(2, job.EnumerateObject().Count());
        Assert.Equal("created", job.GetProperty("status").GetString());
        return job.GetProperty("id").GetGuid();
    }

    private static async Task AssertProblemAsync(
        HttpResponseMessage response, HttpStatusCode status, string code, string? field = null)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var problem = document.RootElement;
        Assert.Equal(7, problem.EnumerateObject().Count());
        Assert.Equal("about:blank", problem.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("title").GetString()));
        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
        Assert.Equal(response.RequestMessage?.RequestUri?.AbsolutePath, problem.GetProperty("instance").GetString());
        Assert.Equal(code, problem.GetProperty("code").GetString());
        var errors = problem.GetProperty("errors");
        if (field is null)
        {
            Assert.Empty(errors.EnumerateObject());
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(Assert.Single(errors.GetProperty(field).EnumerateArray()).GetString()));
        }
    }

    private sealed class JobsApiFactory(string directory) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var database = Path.Combine(directory, "test.db");
            builder.UseSetting("Storage:ConnectionString", $"Data Source={database};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Upload:MaxRequestBodyBytes", "1024");
            builder.UseSetting("Worker:Enabled", "false");
        }
    }
}
