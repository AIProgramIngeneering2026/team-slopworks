using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace TeamSlopworks.Api.Tests;

public sealed class OpenApiContractTests
{
    private static readonly string[] ErrorCodes =
    [
        "invalid_request",
        "invalid_parameters",
        "unsupported_media_type",
        "unsupported_file_format",
        "payload_too_large",
        "idempotency_conflict",
        "job_not_found",
        "job_not_completed",
        "suggestion_not_found",
        "decision_conflict",
        "agent_timeout",
        "agent_invalid_response",
        "internal_error",
        "service_unavailable",
        "ocr_timeout",
        "ocr_invalid_response",
        "ocr_unavailable",
        "unreadable_document",
        "processing_interrupted",
        "processing_failed"
    ];

    private static readonly string[] RequiredProblemFields =
    [
        "type", "title", "status", "detail", "instance", "code", "errors"
    ];

    [Fact]
    public void OpenApi_DefinesEndpointsAndAllErrorCodes()
    {
        var contract = File.ReadAllText(FindOpenApiPath());

        Assert.Contains("version: 0.2.0", contract);
        Assert.Contains("/jobs:", contract);
        Assert.Contains("/jobs/{id}:", contract);
        Assert.Contains("/jobs/{id}/analysis:", contract);
        Assert.Contains("/jobs/{id}/suggestions/{suggestionId}/decision:", contract);
        Assert.Contains("operationId: createJob", contract);
        Assert.Contains("operationId: getJob", contract);
        Assert.Contains("operationId: requestJobAnalysis", contract);
        Assert.Contains("operationId: getJobAnalysis", contract);
        Assert.Contains("operationId: submitOperatorDecision", contract);

        foreach (var code in ErrorCodes)
        {
            Assert.Contains($"- {code}", contract);
        }

        Assert.Contains("required: [type, title, status, detail, instance, code, errors]", contract);
    }

    [Fact]
    public async Task ApiResponses_MatchOpenApiMediaTypesAndProblemShape()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-contract-");
        try
        {
            await using var factory = new ContractFactory(directory.FullName);
            var client = factory.CreateClient();

            using var created = await PostJobAsync(client);
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            Assert.Equal("application/json", created.Content.Headers.ContentType?.MediaType);

            using var pending = await client.GetAsync(created.Headers.Location);
            Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
            Assert.Equal("application/json", pending.Content.Headers.ContentType?.MediaType);
            Assert.NotNull(pending.Headers.RetryAfter);

            using var invalidId = await client.GetAsync("/jobs/not-a-uuid");
            Assert.Equal(HttpStatusCode.BadRequest, invalidId.StatusCode);
            Assert.Equal("application/problem+json", invalidId.Content.Headers.ContentType?.MediaType);
            using var problem = JsonDocument.Parse(await invalidId.Content.ReadAsStringAsync());
            foreach (var field in RequiredProblemFields)
            {
                Assert.True(problem.RootElement.TryGetProperty(field, out _), $"Missing ProblemDetails field: {field}.");
            }

            Assert.Equal("invalid_request", problem.RootElement.GetProperty("code").GetString());

            using var invalidAnalysisId = await client.PostAsync("/jobs/not-a-uuid/analysis", content: null);
            Assert.Equal(HttpStatusCode.BadRequest, invalidAnalysisId.StatusCode);

            using var notCompleted = await client.PostAsync($"{created.Headers.Location}/analysis", content: null);
            Assert.Equal(HttpStatusCode.Conflict, notCompleted.StatusCode);
            using var notCompletedBody = JsonDocument.Parse(await notCompleted.Content.ReadAsStringAsync());
            Assert.Equal("job_not_completed", notCompletedBody.RootElement.GetProperty("code").GetString());

            using var missingAnalysis = await client.GetAsync($"{created.Headers.Location}/analysis");
            Assert.Equal(HttpStatusCode.NotFound, missingAnalysis.StatusCode);
            using var missingAnalysisBody = JsonDocument.Parse(await missingAnalysis.Content.ReadAsStringAsync());
            Assert.Equal("suggestion_not_found", missingAnalysisBody.RootElement.GetProperty("code").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<HttpResponseMessage> PostJobAsync(HttpClient client)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent("%PDF-1.7\ncontract"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs") { Content = form };
        request.Headers.Add("Idempotency-Key", "contract-check");
        return await client.SendAsync(request);
    }

    private static string FindOpenApiPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "api", "openapi.yaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("docs/api/openapi.yaml was not found.");
    }

    private sealed class ContractFactory(string directory) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:ConnectionString",
                $"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Worker:Enabled", "false");
        }
    }
}
