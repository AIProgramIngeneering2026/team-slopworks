using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class MigrationsIntegrationTests : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly string _dbPath;
    private readonly string _connectionString;

    public MigrationsIntegrationTests()
    {
        _directory = Directory.CreateTempSubdirectory("slopworks-p5-migrations-");
        _dbPath = Path.Combine(_directory.FullName, "test.db");
        _connectionString = $"Data Source={_dbPath};Pooling=False";
    }

    [Fact]
    public async Task test_migrations_when_applied_to_empty_sqlite_database_creates_schema_and_history()
    {
        // Arrange
        await using var provider = CreateProvider();

        // Act
        await provider.ApplyDatabaseMigrationsAsync();

        // Assert
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();

        var tables = await ReadSqliteNamesAsync(connection, "table");
        Assert.Contains("Jobs", tables);
        Assert.Contains("IdempotencyRecords", tables);
        Assert.Contains("JobStatusHistory", tables);
        Assert.Contains("__EFMigrationsHistory", tables);

        Assert.True(
            await HasUniqueIndexOnColumnAsync(connection, "IdempotencyRecords", "Key"),
            "IdempotencyRecords.Key must be covered by a unique index.");

        Assert.True(await CountMigrationHistoryAsync(connection) >= 1);
    }

    [Fact]
    public async Task test_migrations_when_applied_twice_is_idempotent()
    {
        // Arrange
        await using var provider = CreateProvider();
        await provider.ApplyDatabaseMigrationsAsync();

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        var migrationsAfterFirstRun = await CountMigrationHistoryAsync(connection);

        // Act
        await provider.ApplyDatabaseMigrationsAsync();

        // Assert
        Assert.Equal(migrationsAfterFirstRun, await CountMigrationHistoryAsync(connection));
    }

    [Fact]
    public async Task test_sqlite_repository_when_saving_outcome_writes_job_and_history_in_single_transaction()
    {
        // Arrange
        await using var provider = CreateProvider();
        await provider.ApplyDatabaseMigrationsAsync();

        var jobId = Guid.NewGuid();
        var expectedResult = new JobResult("migrated outcome", 2, 16);

        await using (var scope = provider.CreateAsyncScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();

            var created = await repository.CreateOrGetIdempotentAsync(
                jobId,
                "p5-migrations-history",
                "request-hash",
                "en",
                $"{jobId:D}.pdf",
                CancellationToken.None);
            Assert.Equal(CreateJobStorageStatus.Created, created.Status);

            var claimed = await repository.TryClaimNextCreatedJobAsync(CancellationToken.None);
            Assert.NotNull(claimed);
            Assert.Equal(jobId, claimed.Id);

            claimed.Job.Start();
            claimed.Job.Complete(expectedResult);
            await repository.SaveJobOutcomeAsync(claimed, CancellationToken.None);
        }

        // Act
        await using (var scope = provider.CreateAsyncScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            var stored = await repository.GetByIdAsync(jobId, CancellationToken.None);

            // Assert
            Assert.NotNull(stored);
            Assert.Equal(jobId, stored.Id);
            Assert.Equal(JobStatus.Done, stored.Job.Status);
            Assert.Equal(expectedResult, stored.Job.Result);

            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var history = await dbContext.JobStatusHistory
                .AsNoTracking()
                .Where(entry => entry.JobId == jobId)
                .OrderBy(entry => entry.Id)
                .Select(entry => new { entry.FromStatus, entry.ToStatus })
                .ToListAsync();

            Assert.Equal(3, history.Count);
            Assert.Null(history[0].FromStatus);
            Assert.Equal("Created", history[0].ToStatus);
            Assert.Equal("Created", history[1].FromStatus);
            Assert.Equal("Running", history[1].ToStatus);
            Assert.Equal("Running", history[2].FromStatus);
            Assert.Equal("Done", history[2].ToStatus);
        }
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
        services.AddInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private static async Task<HashSet<string>> ReadSqliteNamesAsync(
        SqliteConnection connection,
        string objectType)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = $type;";
        command.Parameters.AddWithValue("$type", objectType);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<bool> HasUniqueIndexOnColumnAsync(
        SqliteConnection connection,
        string table,
        string column)
    {
        var uniqueIndexNames = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA index_list('{table}');";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (reader.GetInt32(2) == 1)
                {
                    uniqueIndexNames.Add(reader.GetString(1));
                }
            }
        }

        foreach (var indexName in uniqueIndexNames)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA index_info('{indexName}');";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (!reader.IsDBNull(2) &&
                    string.Equals(reader.GetString(2), column, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task<long> CountMigrationHistoryAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory;";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
