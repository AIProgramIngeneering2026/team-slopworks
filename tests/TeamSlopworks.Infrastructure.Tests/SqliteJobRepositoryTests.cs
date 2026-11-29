using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class SqliteJobRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _connectionString;

    public SqliteJobRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"slopworks-infra-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
        _connectionString = $"Data Source={_dbPath}";
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Migrations_ApplyToEmptyDatabase()
    {
        await using (var context = CreateDbContext())
        {
            await context.Database.MigrateAsync();
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();

        var tables = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.Contains("Jobs", tables);
        Assert.Contains("IdempotencyRecords", tables);
        Assert.Contains("JobStatusHistory", tables);
        Assert.Contains("__EFMigrationsHistory", tables);

        await using var migrationsCommand = connection.CreateCommand();
        migrationsCommand.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory;";
        var migrationCount = Convert.ToInt64(await migrationsCommand.ExecuteScalarAsync());
        Assert.True(migrationCount >= 1);
    }

    [Fact]
    public async Task JobAndResult_SurviveContextRestart()
    {
        await MigrateAsync();

        var jobId = Guid.NewGuid();
        var expectedResult = new JobResult("Recognized OCR text", 3, 19);

        await using (var context = CreateDbContext())
        {
            var repository = new SqliteJobRepository(context);
            var created = await repository.CreateOrGetIdempotentAsync(
                jobId,
                "idem-restart-1",
                "hash-abc",
                "ru",
                $"{jobId:D}.pdf",
                CancellationToken.None);

            Assert.Equal(CreateJobStorageStatus.Created, created.Status);
            Assert.NotNull(created.Job);
            Assert.Equal(JobStatus.Created, created.Job.Job.Status);

            var claimed = await repository.TryClaimNextCreatedJobAsync(CancellationToken.None);
            Assert.NotNull(claimed);
            Assert.Equal(jobId, claimed.Id);
            // Critical invariant: returned Job is Created so Dispatcher.RunAsync can call Start().
            Assert.Equal(JobStatus.Created, claimed.Job.Status);

            claimed.Job.Start();
            claimed.Job.Complete(expectedResult);
            await repository.SaveJobOutcomeAsync(claimed, CancellationToken.None);
        }

        await using (var restartedContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(restartedContext);
            var reloaded = await repository.GetByIdAsync(jobId, CancellationToken.None);

            Assert.NotNull(reloaded);
            Assert.Equal(jobId, reloaded.Id);
            Assert.Equal("ru", reloaded.Language);
            Assert.Equal($"{jobId:D}.pdf", reloaded.FilePath);
            Assert.Equal("idem-restart-1", reloaded.IdempotencyKey);
            Assert.Equal("hash-abc", reloaded.RequestHash);
            Assert.Equal(JobStatus.Done, reloaded.Job.Status);
            Assert.Equal(expectedResult, reloaded.Job.Result);
        }
    }

    [Fact]
    public async Task Idempotency_SameKeySameHash_ReturnsExisting_DifferentHash_ReturnsConflict()
    {
        await MigrateAsync();

        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var thirdId = Guid.NewGuid();

        await using (var context = CreateDbContext())
        {
            var repository = new SqliteJobRepository(context);
            var first = await repository.CreateOrGetIdempotentAsync(
                firstId,
                "idem-key-1",
                "hash-same",
                "en",
                $"{firstId:D}.pdf",
                CancellationToken.None);

            Assert.Equal(CreateJobStorageStatus.Created, first.Status);
            Assert.NotNull(first.Job);
            Assert.Equal(firstId, first.Job.Id);
        }

        await using (var restartedContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(restartedContext);

            var repeatSameHash = await repository.CreateOrGetIdempotentAsync(
                secondId,
                "idem-key-1",
                "hash-same",
                "en",
                $"{secondId:D}.pdf",
                CancellationToken.None);

            Assert.Equal(CreateJobStorageStatus.ExistingMatched, repeatSameHash.Status);
            Assert.NotNull(repeatSameHash.Job);
            Assert.Equal(firstId, repeatSameHash.Job.Id);

            var repeatDifferentHash = await repository.CreateOrGetIdempotentAsync(
                thirdId,
                "idem-key-1",
                "hash-different",
                "ru",
                $"{thirdId:D}.pdf",
                CancellationToken.None);

            Assert.Equal(CreateJobStorageStatus.IdempotencyConflict, repeatDifferentHash.Status);
            Assert.Null(repeatDifferentHash.Job);

            var totalJobs = await restartedContext.Jobs.CountAsync();
            Assert.Equal(1, totalJobs);
        }
    }

    [Fact]
    public async Task SaveJobOutcome_IsAtomicSingleTransaction()
    {
        await MigrateAsync();

        var jobId = Guid.NewGuid();
        JobRecord claimed;

        await using (var setupContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(setupContext);
            await repository.CreateOrGetIdempotentAsync(
                jobId,
                "idem-tx-1",
                "hash-tx",
                "en",
                $"{jobId:D}.pdf",
                CancellationToken.None);

            claimed = (await repository.TryClaimNextCreatedJobAsync(CancellationToken.None))!;
            Assert.NotNull(claimed);

            await setupContext.Database.ExecuteSqlRawAsync(
                """
                CREATE TRIGGER fail_history
                BEFORE INSERT ON JobStatusHistory
                WHEN NEW.ToStatus = 'Done'
                BEGIN
                    SELECT RAISE(ABORT, 'simulated failure');
                END;
                """);
        }

        await using (var failingContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(failingContext);
            claimed.Job.Start();
            claimed.Job.Complete(new JobResult("should rollback", 2, 15));

            await Assert.ThrowsAnyAsync<Exception>(() =>
                repository.SaveJobOutcomeAsync(claimed, CancellationToken.None));
        }

        await using (var verifyContext = CreateDbContext())
        {
            var persistedJob = await verifyContext.Jobs
                .AsNoTracking()
                .SingleAsync(j => j.Id == jobId);

            Assert.Equal(JobStatus.Running.ToString(), persistedJob.Status);
            Assert.Null(persistedJob.ResultText);
            Assert.Null(persistedJob.ResultWordCount);
            Assert.Null(persistedJob.ResultCharacterCount);

            var doneHistoryCount = await verifyContext.JobStatusHistory
                .AsNoTracking()
                .CountAsync(h => h.JobId == jobId && h.ToStatus == "Done");

            Assert.Equal(0, doneHistoryCount);
        }
    }

    [Fact]
    public async Task RecoverInterruptedJobs_MarksRunningAsFailed()
    {
        await MigrateAsync();

        var runningJobId = Guid.NewGuid();
        var createdJobId = Guid.NewGuid();

        await using (var setupContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(setupContext);
            await repository.CreateOrGetIdempotentAsync(
                runningJobId,
                "idem-recover-1",
                "hash-1",
                "ru",
                $"{runningJobId:D}.pdf",
                CancellationToken.None);
            await repository.TryClaimNextCreatedJobAsync(CancellationToken.None);

            await repository.CreateOrGetIdempotentAsync(
                createdJobId,
                "idem-recover-2",
                "hash-2",
                "ru",
                $"{createdJobId:D}.pdf",
                CancellationToken.None);
        }

        await using (var recoverContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(recoverContext);
            var recoveredCount = await repository.RecoverInterruptedJobsAsync(CancellationToken.None);
            Assert.Equal(1, recoveredCount);
        }

        await using (var verifyContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(verifyContext);
            var recoveredJob = await repository.GetByIdAsync(runningJobId, CancellationToken.None);
            var untouchedJob = await repository.GetByIdAsync(createdJobId, CancellationToken.None);

            Assert.NotNull(recoveredJob);
            Assert.Equal(JobStatus.Failed, recoveredJob.Job.Status);
            Assert.NotNull(recoveredJob.Job.Failure);
            Assert.Equal("processing_interrupted", recoveredJob.Job.Failure.Code);

            Assert.NotNull(untouchedJob);
            Assert.Equal(JobStatus.Created, untouchedJob.Job.Status);

            var failedHistoryCount = await verifyContext.JobStatusHistory
                .CountAsync(h => h.JobId == runningJobId && h.FromStatus == "Running" && h.ToStatus == "Failed");
            Assert.Equal(1, failedHistoryCount);
        }
    }

    [Fact]
    public async Task SaveJobOutcome_FailedJobPreservesFailureMetadata()
    {
        await MigrateAsync();

        var jobId = Guid.NewGuid();
        await using (var context = CreateDbContext())
        {
            var repository = new SqliteJobRepository(context);
            await repository.CreateOrGetIdempotentAsync(
                jobId,
                "idem-fail-1",
                "hash-fail",
                "en",
                $"{jobId:D}.pdf",
                CancellationToken.None);

            var claimed = (await repository.TryClaimNextCreatedJobAsync(CancellationToken.None))!;
            claimed.Job.Start();
            claimed.Job.Fail(new JobFailure("processing_failed", "OCR crashed") { ToolCode = "ocr_exit_1" });
            await repository.SaveJobOutcomeAsync(claimed, CancellationToken.None);
        }

        await using (var verifyContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(verifyContext);
            var reloaded = await repository.GetByIdAsync(jobId, CancellationToken.None);

            Assert.NotNull(reloaded);
            Assert.Equal(JobStatus.Failed, reloaded.Job.Status);
            Assert.NotNull(reloaded.Job.Failure);
            Assert.Equal("processing_failed", reloaded.Job.Failure.Code);
            Assert.Equal("OCR crashed", reloaded.Job.Failure.Detail);
            Assert.Equal("ocr_exit_1", reloaded.Job.Failure.ToolCode);
        }
    }

    [Fact]
    public async Task SaveJobOutcome_RejectsStaleWorkerAfterRecovery_WithoutModifyingStateOrHistory()
    {
        await MigrateAsync();

        var jobId = Guid.NewGuid();
        JobRecord claimed;

        await using (var setupContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(setupContext);
            await repository.CreateOrGetIdempotentAsync(
                jobId,
                "idem-stale-1",
                "hash-stale",
                "ru",
                $"{jobId:D}.pdf",
                CancellationToken.None);

            claimed = (await repository.TryClaimNextCreatedJobAsync(CancellationToken.None))!;
            Assert.Equal(1, await repository.RecoverInterruptedJobsAsync(CancellationToken.None));
        }

        await using (var staleContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(staleContext);
            claimed.Job.Start();
            claimed.Job.Complete(new JobResult("stale result", 2, 12));

            var ex = await Assert.ThrowsAsync<InvalidJobTransitionException>(() =>
                repository.SaveJobOutcomeAsync(claimed, CancellationToken.None));
            Assert.Equal(JobStatus.Failed, ex.CurrentStatus);
            Assert.Equal(JobStatus.Done, ex.RequestedStatus);
        }

        await using (var verifyContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(verifyContext);
            var persisted = await repository.GetByIdAsync(jobId, CancellationToken.None);

            Assert.NotNull(persisted);
            Assert.Equal(JobStatus.Failed, persisted.Job.Status);
            Assert.Null(persisted.Job.Result);
            Assert.Equal("processing_interrupted", persisted.Job.Failure?.Code);

            var history = await verifyContext.JobStatusHistory
                .AsNoTracking()
                .Where(h => h.JobId == jobId)
                .OrderBy(h => h.Id)
                .Select(h => new { h.FromStatus, h.ToStatus })
                .ToListAsync();

            Assert.Equal(3, history.Count);
            Assert.Equal("Created", history[0].ToStatus);
            Assert.Equal("Running", history[1].ToStatus);
            Assert.Equal("Failed", history[2].ToStatus);
        }
    }

    [Fact]
    public async Task SaveJobOutcome_RejectsDuplicateSaveAfterDone_WithoutModifyingStateOrHistory()
    {
        await MigrateAsync();

        var jobId = Guid.NewGuid();
        var originalResult = new JobResult("first result", 2, 12);

        await using (var context = CreateDbContext())
        {
            var repository = new SqliteJobRepository(context);
            await repository.CreateOrGetIdempotentAsync(
                jobId,
                "idem-dup-done",
                "hash-dup-done",
                "en",
                $"{jobId:D}.pdf",
                CancellationToken.None);

            var claimed = (await repository.TryClaimNextCreatedJobAsync(CancellationToken.None))!;
            claimed.Job.Start();
            claimed.Job.Complete(originalResult);
            await repository.SaveJobOutcomeAsync(claimed, CancellationToken.None);

            var secondJob = new Job();
            secondJob.Start();
            secondJob.Complete(new JobResult("overwritten result", 2, 18));
            var duplicateRecord = claimed with { Job = secondJob };

            var ex = await Assert.ThrowsAsync<InvalidJobTransitionException>(() =>
                repository.SaveJobOutcomeAsync(duplicateRecord, CancellationToken.None));
            Assert.Equal(JobStatus.Done, ex.CurrentStatus);
            Assert.Equal(JobStatus.Done, ex.RequestedStatus);
        }

        await using (var verifyContext = CreateDbContext())
        {
            var repository = new SqliteJobRepository(verifyContext);
            var persisted = await repository.GetByIdAsync(jobId, CancellationToken.None);

            Assert.NotNull(persisted);
            Assert.Equal(JobStatus.Done, persisted.Job.Status);
            Assert.Equal(originalResult, persisted.Job.Result);

            var doneHistoryCount = await verifyContext.JobStatusHistory
                .AsNoTracking()
                .CountAsync(h => h.JobId == jobId && h.ToStatus == "Done");
            Assert.Equal(1, doneHistoryCount);
        }
    }

    [Fact]
    public async Task AddInfrastructure_CreatesSqliteDirectoryAndAppliesMigrations()
    {
        var nestedDbPath = Path.Combine(_tempDir, "nested", "sub", "app.db");
        var filesDir = Path.Combine(_tempDir, "nested", "files");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:ConnectionString"] = $"Data Source={nestedDbPath}",
                ["Storage:FilesDirectory"] = filesDir
            })
            .Build();

        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

        await using var provider = services.BuildServiceProvider();
        await provider.ApplyDatabaseMigrationsAsync();

        Assert.True(File.Exists(nestedDbPath));
        await using var scope = provider.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var files = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        Assert.IsType<SqliteJobRepository>(repo);
        Assert.NotNull(files);
    }

    private AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connectionString)
            .Options;
        return new AppDbContext(options);
    }

    private async Task MigrateAsync()
    {
        await using var context = CreateDbContext();
        await context.Database.MigrateAsync();
    }
}
