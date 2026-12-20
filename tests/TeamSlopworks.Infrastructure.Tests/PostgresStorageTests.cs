using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Diagnostics;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class PostgresStorageTests
{
    [Theory]
    [InlineData("Postgres", "Host=localhost;Port=5432;Database=slopworks;Username=slopworks;Password=local")]
    [InlineData("PostgreSQL", "Host=localhost;Port=5432;Database=slopworks;Username=slopworks;Password=local")]
    [InlineData("Npgsql", "Host=localhost;Port=5432;Database=slopworks;Username=slopworks;Password=local")]
    [InlineData("Sqlite", "Host=postgres;Port=5432;Database=slopworks;Username=slopworks;Password=local")]
    [InlineData("", "postgresql://slopworks:local@postgres:5432/slopworks")]
    public async Task AddInfrastructure_WithPostgresConfiguration_RegistersPostgresDbContextAndMigrations(
        string providerName,
        string connectionString)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Provider"] = providerName,
                ["Storage:ConnectionString"] = connectionString,
                ["Storage:FilesDirectory"] = Path.Combine(Path.GetTempPath(), "slopworks-pg-test-files")
            })
            .Build();

        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

        // Act
        await using var serviceProvider = services.BuildServiceProvider();
        await using var scope = serviceProvider.CreateAsyncScope();
        var appDbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var postgresDbContext = scope.ServiceProvider.GetRequiredService<PostgresAppDbContext>();
        var migrations = postgresDbContext.Database.GetMigrations().ToList();

        // Assert
        Assert.Same(postgresDbContext, appDbContext);
        Assert.Contains(migrations, id => id.EndsWith("_InitialPostgres", StringComparison.Ordinal));
        Assert.Contains(migrations, id => id.EndsWith("_AddCreationCorrelationIdPostgres", StringComparison.Ordinal));
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", postgresDbContext.Database.ProviderName);
    }

    [Fact]
    public void PostgresAppDbContextFactory_CreatesContextWithNpgsqlProvider()
    {
        // Arrange
        var factory = new PostgresAppDbContextFactory();

        // Act
        using var context = factory.CreateDbContext([]);

        // Assert
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", context.Database.ProviderName);
        Assert.True(context.Database.GetMigrations().Count() >= 2);
    }

    [Fact]
    public void DatabaseAvailability_IdentifiesUnavailableExceptionsIncludingPostgresAndNetworkErrors()
    {
        // Arrange & Assert
        Assert.True(DatabaseAvailability.IsUnavailableException(new IOException("disk error")));
        Assert.True(DatabaseAvailability.IsUnavailableException(new UnauthorizedAccessException("denied")));
        Assert.True(DatabaseAvailability.IsUnavailableException(new SqliteException("busy", 5)));
        Assert.True(DatabaseAvailability.IsUnavailableException(new NpgsqlException("connection refused")));
        Assert.True(DatabaseAvailability.IsUnavailableException(new SocketException()));
        Assert.True(DatabaseAvailability.IsUnavailableException(new TimeoutException("timed out")));
        Assert.True(DatabaseAvailability.IsUnavailableException(
            new DbUpdateException("db update failed", new NpgsqlException("postgres down"))));
        Assert.True(DatabaseAvailability.IsUnavailableException(
            new InvalidOperationException("transient failure", new SocketException())));

        Assert.False(DatabaseAvailability.IsUnavailableException(new ArgumentException("bad argument")));
        Assert.False(DatabaseAvailability.IsUnavailableException(new InvalidOperationException("plain error")));
        Assert.False(DatabaseAvailability.IsUnavailableException(new SqliteException("constraint", 19)));
    }

    [Fact]
    public async Task SqliteRepository_PersistsAndReturnsCreationCorrelationIdAcrossReadsAndClaim()
    {
        // Arrange
        var tempDir = Directory.CreateTempSubdirectory("slopworks-corr-");
        try
        {
            var dbPath = Path.Combine(tempDir.FullName, "test.db");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:Provider"] = "Sqlite",
                    ["Storage:ConnectionString"] = $"Data Source={dbPath};Pooling=False",
                    ["Storage:FilesDirectory"] = Path.Combine(tempDir.FullName, "files")
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddInfrastructure(configuration);

            await using var provider = services.BuildServiceProvider();
            await provider.ApplyDatabaseMigrationsAsync();

            var jobId = Guid.NewGuid();
            const string correlationId = "corr-p7-create-001";

            // Act
            await using var scope = provider.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            var probe = scope.ServiceProvider.GetRequiredService<IDatabaseReadinessProbe>();

            var probeResult = await probe.CheckAsync(CancellationToken.None);
            var created = await repository.CreateOrGetIdempotentAsync(
                jobId,
                "idem-corr-001",
                "hash-001",
                "ru",
                $"{jobId:D}.pdf",
                CancellationToken.None,
                creationCorrelationId: correlationId);

            var fetched = await repository.GetByIdAsync(jobId, CancellationToken.None);
            var claimed = await repository.TryClaimNextCreatedJobAsync(CancellationToken.None);

            // Assert
            Assert.True(probeResult.IsReady);
            Assert.Equal(CreateJobStorageStatus.Created, created.Status);
            Assert.Equal(correlationId, created.Job?.CreationCorrelationId);
            Assert.Equal(correlationId, fetched?.CreationCorrelationId);
            Assert.Equal(correlationId, claimed?.CreationCorrelationId);
        }
        finally
        {
            if (Directory.Exists(tempDir.FullName))
            {
                Directory.Delete(tempDir.FullName, recursive: true);
            }
        }
    }

    [Fact]
    public async Task InMemoryRepository_AndDiagnosticsHooks_PreserveCorrelationAndLogWithoutThrowing()
    {
        // Arrange
        var repository = new InMemoryJobRepository();
        var correlationContext = new CorrelationContext();
        var eventLogger = new JobEventLogger(NullLogger<JobEventLogger>.Instance);
        var jobId = Guid.NewGuid();

        // Act
        Assert.Null(correlationContext.CorrelationId);
        Assert.Null(correlationContext.JobId);

        using (var outer = correlationContext.BeginScope("corr-outer", jobId))
        {
            Assert.Equal("corr-outer", correlationContext.CorrelationId);
            Assert.Equal(jobId, correlationContext.JobId);

            using (correlationContext.BeginScope("corr-inner"))
            {
                Assert.Equal("corr-inner", correlationContext.CorrelationId);
                Assert.Equal(jobId, correlationContext.JobId);
            }

            Assert.Equal("corr-outer", correlationContext.CorrelationId);
            outer.Dispose();
            outer.Dispose(); // idempotent dispose
        }

        Assert.Null(correlationContext.CorrelationId);
        Assert.Null(correlationContext.JobId);

        var created = await repository.CreateOrGetIdempotentAsync(
            jobId,
            "mem-corr-001",
            "hash-mem",
            "en",
            $"{jobId:D}.pdf",
            CancellationToken.None,
            creationCorrelationId: "corr-mem-1");

        var fetched = await repository.GetByIdAsync(jobId, CancellationToken.None);

        eventLogger.LogJobCreated(jobId, "corr-mem-1", "en", "created");
        eventLogger.LogJobFetched(jobId, "corr-mem-2", JobStatus.Created);
        eventLogger.LogJobStarted(jobId, "corr-mem-1", "en");
        eventLogger.LogJobCompleted(jobId, "corr-mem-1", 4, 24);
        eventLogger.LogJobFailed(jobId, "corr-mem-1", "ocr_timeout", "OCR service timed out.");
        eventLogger.LogExternalOcrAttempt(jobId, "corr-mem-1", "succeeded", httpStatus: 200);
        eventLogger.LogExternalOcrAttempt(jobId, "corr-mem-1", "failed", errorCode: "ocr_timeout", httpStatus: 504);

        // Assert
        Assert.Equal("corr-mem-1", created.Job?.CreationCorrelationId);
        Assert.Equal("corr-mem-1", fetched?.CreationCorrelationId);
        Assert.Equal(string.Empty, LogRedactor.Sanitize(null));
        Assert.Equal("safe", LogRedactor.Sanitize("safe"));
    }
}
