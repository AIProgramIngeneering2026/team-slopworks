using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamSlopworks.Application.Analysis;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure;
using TeamSlopworks.Infrastructure.Diagnostics;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class JobSuggestionMigrationsTests : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly string _dbPath;
    private readonly string _connectionString;

    public JobSuggestionMigrationsTests()
    {
        _directory = Directory.CreateTempSubdirectory("slopworks-p8-migrations-");
        _dbPath = Path.Combine(_directory.FullName, "test.db");
        _connectionString = $"Data Source={_dbPath};Pooling=False";
    }

    [Fact]
    public async Task Migrations_CreateJobSuggestionsAndOperatorDecisionsTablesAndUniqueIndex()
    {
        await using var provider = CreateProvider();
        await provider.ApplyDatabaseMigrationsAsync();

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();

        var tables = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.Contains("JobSuggestions", tables);
        Assert.Contains("OperatorDecisions", tables);

        var postgresFactory = new PostgresAppDbContextFactory();
        await using var postgresContext = postgresFactory.CreateDbContext([]);
        var pgMigrations = postgresContext.Database.GetMigrations().ToList();
        Assert.Contains(pgMigrations, id => id.EndsWith("_AddJobSuggestionsAndDecisionsPostgres", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JobSuggestionRepository_PersistsSuggestionAndDecisionWithIdempotencyAndConflict()
    {
        await using var provider = CreateProvider();
        await provider.ApplyDatabaseMigrationsAsync();

        var jobId = Guid.NewGuid();
        var suggestionId = Guid.NewGuid();

        await using (var scope = provider.CreateAsyncScope())
        {
            var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            await jobRepo.CreateOrGetIdempotentAsync(jobId, "p8-idem", "hash", "ru", $"{jobId:D}.pdf", CancellationToken.None);
            var claimed = await jobRepo.TryClaimNextCreatedJobAsync(CancellationToken.None);
            claimed!.Job.Start();
            claimed.Job.Complete(new JobResult("hello world", 2, 11));
            await jobRepo.SaveJobOutcomeAsync(claimed, CancellationToken.None);

            var repo = scope.ServiceProvider.GetRequiredService<IJobSuggestionRepository>();
            var candidate = new JobSuggestionRecord(
                suggestionId,
                jobId,
                1,
                new AgentSuggestion(
                    SuggestionActions.AcceptResult,
                    "OCR succeeded",
                    [new SuggestionEvidence("status", "done"), new SuggestionEvidence("word_count", "2")],
                    0.9),
                DateTimeOffset.UtcNow,
                "corr-analysis-1");

            var (saved, created) = await repo.SaveOrGetSuggestionAsync(candidate, CancellationToken.None);
            Assert.True(created);
            Assert.Equal(suggestionId, saved.Id);

            var duplicateCandidate = candidate with { Id = Guid.NewGuid() };
            var (existing, createdAgain) = await repo.SaveOrGetSuggestionAsync(duplicateCandidate, CancellationToken.None);
            Assert.False(createdAgain);
            Assert.Equal(suggestionId, existing.Id);

            var missingSuggestion = await repo.RecordDecisionAsync(
                jobId,
                Guid.NewGuid(),
                OperatorDecisionChoices.Accept,
                "Valid",
                "corr-d0",
                CancellationToken.None);
            Assert.Equal(RecordDecisionStorageStatus.NotFound, missingSuggestion.Status);

            var decisionSaved = await repo.RecordDecisionAsync(
                jobId,
                suggestionId,
                OperatorDecisionChoices.Accept,
                "Looks good",
                "corr-d1",
                CancellationToken.None);
            Assert.Equal(RecordDecisionStorageStatus.Saved, decisionSaved.Status);
            Assert.NotNull(decisionSaved.Suggestion?.Decision);

            var decisionReplay = await repo.RecordDecisionAsync(
                jobId,
                suggestionId,
                OperatorDecisionChoices.Accept,
                "Looks good",
                "corr-d2",
                CancellationToken.None);
            Assert.Equal(RecordDecisionStorageStatus.IdempotentReplay, decisionReplay.Status);
            Assert.Equal(
                decisionSaved.Suggestion!.Decision!.DecidedAtUtc,
                decisionReplay.Suggestion!.Decision!.DecidedAtUtc);

            var decisionConflict = await repo.RecordDecisionAsync(
                jobId,
                suggestionId,
                OperatorDecisionChoices.Reject,
                "Changed mind",
                "corr-d3",
                CancellationToken.None);
            Assert.Equal(RecordDecisionStorageStatus.Conflict, decisionConflict.Status);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IJobSuggestionRepository>();
            var persisted = await repo.GetByJobIdAsync(jobId, 1, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(suggestionId, persisted.Id);
            Assert.Equal(OperatorDecisionChoices.Accept, persisted.Decision?.Choice);
            Assert.Equal("Looks good", persisted.Decision?.Comment);
        }

        var eventLogger = new JobEventLogger(NullLogger<JobEventLogger>.Instance);
        eventLogger.LogJobAnalysis(jobId, suggestionId, "corr-a1", "created");
        eventLogger.LogJobAnalysis(jobId, null, "corr-a2", "validation_failed", "agent_invalid_response", "invalid_confidence");
        eventLogger.LogOperatorDecision(jobId, suggestionId, "corr-d1", "accept", "saved");
        eventLogger.LogOperatorDecision(jobId, suggestionId, "corr-d3", "reject", "conflict", "decision_conflict");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory.FullName))
        {
            Directory.Delete(_directory.FullName, recursive: true);
        }
    }

    private ServiceProvider CreateProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:ConnectionString"] = _connectionString,
                ["Storage:FilesDirectory"] = Path.Combine(_directory.FullName, "files")
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);
        services.AddProcessing(configuration);
        return services.BuildServiceProvider();
    }
}
