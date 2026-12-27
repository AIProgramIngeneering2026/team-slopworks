using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TeamSlopworks.Infrastructure.Persistence;
using TeamSlopworks.Infrastructure.Persistence.Entities;
using Xunit.Abstractions;

namespace TeamSlopworks.Api.Tests;

public sealed class JobAnalysisMigrationCompatibilityTests(ITestOutputHelper output)
{
    private const string P7Migration = "20261220153022_AddCreationCorrelationId";
    private const string P8Migration = "20261227154404_AddJobSuggestionsAndDecisions";
    private const string Comment = "Сверю с журналом провайдера";

    [Fact]
    public async Task P7Job_KeepsLegacyResponseAndPersistsDecisionAcrossP8Restart()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-p8-compat-");
        try
        {
            var jobId = Guid.Parse("8c7d8397-47fa-4f09-9c86-32b46f9d8072");
            var jobUrl = $"/jobs/{jobId:D}";
            var analysisUrl = $"{jobUrl}/analysis";
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connectionString).Options;
            await SeedP7JobAsync(options, jobId);

            // Response captured from the pre-P8 executable against this same fixture.
            using var legacy = JsonDocument.Parse(
                $$"""
                {
                  "id": "{{jobId:D}}",
                  "status": "failed",
                  "error": {
                    "type": "about:blank",
                    "title": "Gateway Timeout",
                    "status": 504,
                    "detail": "OCR не ответил за две попытки.",
                    "instance": "{{jobUrl}}",
                    "code": "ocr_timeout",
                    "errors": {}
                  }
                }
                """);

            string legacyAfterMigration;
            JsonElement decided;
            await using (var first = new MigrationFactory(directory.FullName, connectionString))
            {
                using var client = first.CreateClient();
                await using (var db = new AppDbContext(options))
                {
                    Assert.Contains(P8Migration, await db.Database.GetAppliedMigrationsAsync());
                }

                using var oldResponse = await client.GetAsync(jobUrl);
                var legacyBody = await ReadAsync(oldResponse, HttpStatusCode.OK, "2: legacy GET after migration");
                Assert.True(JsonElement.DeepEquals(legacy.RootElement, legacyBody));
                legacyAfterMigration = legacyBody.GetRawText();

                using var missing = await client.GetAsync(analysisUrl);
                var missingBody = await ReadAsync(missing, HttpStatusCode.NotFound, "2: analysis before proposal");
                Assert.Equal("suggestion_not_found", missingBody.GetProperty("code").GetString());

                using var premature = await client.PostAsJsonAsync(
                    $"{jobUrl}/suggestions/{Guid.NewGuid():D}/decision", new { choice = "accept", comment = Comment });
                var prematureBody = await ReadAsync(premature, HttpStatusCode.NotFound, "2: decision before proposal");
                Assert.Equal("suggestion_not_found", prematureBody.GetProperty("code").GetString());

                using var created = await client.PostAsync(analysisUrl, null);
                var pending = await ReadAsync(created, HttpStatusCode.Created, "3: create proposal");
                Assert.Equal(analysisUrl, created.Headers.Location?.OriginalString);
                Assert.Equal("awaiting_decision", pending.GetProperty("status").GetString());
                Assert.Equal(JsonValueKind.Null, pending.GetProperty("decision").ValueKind);
                var suggestion = pending.GetProperty("suggestion");
                Assert.Equal("check_ocr_provider", suggestion.GetProperty("action").GetString());
                Assert.NotEmpty(suggestion.GetProperty("evidence").EnumerateArray());
                Assert.InRange(suggestion.GetProperty("confidence").GetDouble(), 0, 1);
                var suggestionId = pending.GetProperty("suggestionId").GetGuid();
                var decisionUrl = $"{jobUrl}/suggestions/{suggestionId:D}/decision";

                using var duplicate = await client.PostAsync(decisionUrl, new StringContent(
                    """{"choice":"accept","choice":"reject","comment":"ambiguous"}""", Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, duplicate.StatusCode);

                using var saved = await client.PostAsJsonAsync(decisionUrl, new { choice = "accept", comment = Comment });
                decided = await ReadAsync(saved, HttpStatusCode.OK, "3: record decision");
                Assert.Equal("decided", decided.GetProperty("status").GetString());
                Assert.Equal(suggestionId, decided.GetProperty("suggestionId").GetGuid());
                Assert.True(JsonElement.DeepEquals(suggestion, decided.GetProperty("suggestion")));
                var decision = decided.GetProperty("decision");
                Assert.Equal("accept", decision.GetProperty("choice").GetString());
                Assert.Equal(Comment, decision.GetProperty("comment").GetString());
                Assert.Equal(TimeSpan.Zero, decision.GetProperty("decidedAtUtc").GetDateTimeOffset().Offset);

                using var replay = await client.PostAsJsonAsync(decisionUrl, new { choice = "accept", comment = $" {Comment} " });
                Assert.True(JsonElement.DeepEquals(decided, await ReadAsync(replay, HttpStatusCode.OK, "3: replay")));

                using var conflict = await client.PostAsJsonAsync(decisionUrl, new { choice = "accept", comment = "Изменённый комментарий" });
                var conflictBody = await ReadAsync(conflict, HttpStatusCode.Conflict, "3: changed comment");
                Assert.Equal("decision_conflict", conflictBody.GetProperty("code").GetString());
            }

            await using var second = new MigrationFactory(directory.FullName, connectionString);
            using var restartedClient = second.CreateClient();
            using var restored = await restartedClient.GetAsync(analysisUrl);
            var restoredBody = await ReadAsync(restored, HttpStatusCode.OK, "4: restored analysis and decision");
            Assert.True(JsonElement.DeepEquals(decided, restoredBody));

            using var finalResponse = await restartedClient.GetAsync(jobUrl);
            var finalBody = await ReadAsync(finalResponse, HttpStatusCode.OK, "5: legacy GET after restart");
            Assert.Equal(legacyAfterMigration, finalBody.GetRawText());
            Assert.True(JsonElement.DeepEquals(legacy.RootElement, finalBody));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompetingDecisions_SaveOneWinnerAndRejectTheOther()
    {
        var directory = Directory.CreateTempSubdirectory("slopworks-p8-race-");
        try
        {
            var jobId = Guid.NewGuid();
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connectionString).Options;
            await SeedP7JobAsync(options, jobId);

            await using var factory = new MigrationFactory(directory.FullName, connectionString);
            using var client = factory.CreateClient();
            using var created = await client.PostAsync($"/jobs/{jobId:D}/analysis", null);
            var proposal = await ReadAsync(created, HttpStatusCode.Created, "create proposal");
            var suggestionId = proposal.GetProperty("suggestionId").GetGuid();
            var decisionUrl = $"/jobs/{jobId:D}/suggestions/{suggestionId:D}/decision";

            var accept = client.PostAsJsonAsync(decisionUrl, new { choice = "accept", comment = "Проверено" });
            var reject = client.PostAsJsonAsync(decisionUrl, new { choice = "reject", comment = "Нужно уточнение" });
            await Task.WhenAll(accept, reject);
            using var accepted = await accept;
            using var rejected = await reject;
            var responses = new[] { accepted, rejected };
            var winner = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
            var loser = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            var winningBody = await ReadAsync(winner, HttpStatusCode.OK, "winning decision");
            var losingBody = await ReadAsync(loser, HttpStatusCode.Conflict, "losing decision");
            Assert.Equal("decision_conflict", losingBody.GetProperty("code").GetString());
            Assert.Equal(
                winner == accepted ? "accept" : "reject",
                winningBody.GetProperty("decision").GetProperty("choice").GetString());

            await using var db = new AppDbContext(options);
            Assert.Equal(1, await db.OperatorDecisions.CountAsync());
            Assert.Equal("Failed", (await db.Jobs.SingleAsync()).Status);
            Assert.Empty(await db.JobStatusHistory.ToListAsync());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task SeedP7JobAsync(DbContextOptions<AppDbContext> options, Guid jobId)
    {
        await using var db = new AppDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync(P7Migration);
        Assert.Equal(P7Migration, (await db.Database.GetAppliedMigrationsAsync()).Last());
        var now = DateTimeOffset.UtcNow;
        db.Jobs.Add(new JobEntity
        {
            Id = jobId,
            Status = "Failed",
            Language = "ru",
            FilePath = "legacy.pdf",
            RequestHash = "legacy-hash",
            FailureCode = "ocr_timeout",
            FailureDetail = "Private provider detail",
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();
    }

    private async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode status, string step)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        output.WriteLine($"{step}: {(int)response.StatusCode} {JsonSerializer.Serialize(document.RootElement, EvidenceOutputOptions)}");
        Assert.Equal(status, response.StatusCode);
        return document.RootElement.Clone();
    }

    private static readonly JsonSerializerOptions EvidenceOutputOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class MigrationFactory(string directory, string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:Provider", "SQLite");
            builder.UseSetting("Storage:ConnectionString", connectionString);
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Worker:Enabled", "false");
        }
    }
}
