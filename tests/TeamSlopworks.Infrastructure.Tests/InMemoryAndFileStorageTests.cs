using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Files;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class InMemoryAndFileStorageTests : IDisposable
{
    private readonly string _tempDir;

    public InMemoryAndFileStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"slopworks-files-tests-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task InMemoryJobRepository_SupportsLifecycleIdempotencyAndRecovery()
    {
        var repository = new InMemoryJobRepository();
        var jobId = Guid.NewGuid();

        var created = await repository.CreateOrGetIdempotentAsync(
            jobId,
            "mem-key-1",
            "hash-1",
            "ru",
            $"{jobId:D}.pdf",
            CancellationToken.None);

        Assert.Equal(CreateJobStorageStatus.Created, created.Status);
        Assert.NotNull(created.Job);
        Assert.Equal(JobStatus.Created, created.Job.Job.Status);

        var matched = await repository.CreateOrGetIdempotentAsync(
            Guid.NewGuid(),
            "mem-key-1",
            "hash-1",
            "ru",
            "other.pdf",
            CancellationToken.None);
        Assert.Equal(CreateJobStorageStatus.ExistingMatched, matched.Status);
        Assert.Equal(jobId, matched.Job?.Id);

        var conflict = await repository.CreateOrGetIdempotentAsync(
            Guid.NewGuid(),
            "mem-key-1",
            "hash-different",
            "en",
            "other.pdf",
            CancellationToken.None);
        Assert.Equal(CreateJobStorageStatus.IdempotencyConflict, conflict.Status);
        Assert.Null(conflict.Job);

        var claimed = await repository.TryClaimNextCreatedJobAsync(CancellationToken.None);
        Assert.NotNull(claimed);
        Assert.Equal(jobId, claimed.Id);
        Assert.Equal(JobStatus.Created, claimed.Job.Status);
        Assert.Null(await repository.TryClaimNextCreatedJobAsync(CancellationToken.None));

        var recovered = await repository.RecoverInterruptedJobsAsync(CancellationToken.None);
        Assert.Equal(1, recovered);

        var reloaded = await repository.GetByIdAsync(jobId, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal(JobStatus.Failed, reloaded.Job.Status);
        Assert.Equal("processing_interrupted", reloaded.Job.Failure?.Code);
    }

    [Fact]
    public async Task InMemoryJobRepository_SavesDoneOutcome()
    {
        var repository = new InMemoryJobRepository();
        var jobId = Guid.NewGuid();
        var expected = new JobResult("hello", 1, 5);

        await repository.CreateOrGetIdempotentAsync(
            jobId,
            "mem-key-done",
            "hash-done",
            "en",
            $"{jobId:D}.pdf",
            CancellationToken.None);

        var claimed = (await repository.TryClaimNextCreatedJobAsync(CancellationToken.None))!;
        claimed.Job.Start();
        claimed.Job.Complete(expected);
        await repository.SaveJobOutcomeAsync(claimed, CancellationToken.None);

        var reloaded = await repository.GetByIdAsync(jobId, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal(JobStatus.Done, reloaded.Job.Status);
        Assert.Equal(expected, reloaded.Job.Result);

        var secondJob = new Job();
        secondJob.Start();
        secondJob.Complete(new JobResult("stale", 1, 5));
        var ex = await Assert.ThrowsAsync<InvalidJobTransitionException>(() =>
            repository.SaveJobOutcomeAsync(claimed with { Job = secondJob }, CancellationToken.None));
        Assert.Equal(JobStatus.Done, ex.CurrentStatus);
        Assert.Equal(JobStatus.Done, ex.RequestedStatus);

        var unchanged = await repository.GetByIdAsync(jobId, CancellationToken.None);
        Assert.Equal(expected, unchanged?.Job.Result);
    }

    [Fact]
    public async Task LocalFileStorage_SavesReadsDeletesAndBlocksPathTraversal()
    {
        var storage = new LocalFileStorage(Options.Create(new StorageOptions
        {
            FilesDirectory = _tempDir
        }));

        var jobId = Guid.NewGuid();
        var payload = "%PDF-1.4\nhello"u8.ToArray();

        var relativePath = await storage.SaveAsync(jobId, payload, CancellationToken.None);
        Assert.Equal($"{jobId:D}.pdf", relativePath);

        await using (var stream = await storage.OpenReadAsync(relativePath, CancellationToken.None))
        {
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            Assert.Equal(payload, memory.ToArray());
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await storage.OpenReadAsync("../escape.pdf", CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.DeleteIfExistsAsync("../escape.pdf", CancellationToken.None));

        await storage.DeleteIfExistsAsync(relativePath, CancellationToken.None);
        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await storage.OpenReadAsync(relativePath, CancellationToken.None));
    }

    [Fact]
    public async Task InMemoryFileStorage_SavesReadsAndDeletes()
    {
        var storage = new InMemoryFileStorage();
        var jobId = Guid.NewGuid();
        var payload = "%PDF-1.4\nmemory"u8.ToArray();

        var key = await storage.SaveAsync(jobId, payload, CancellationToken.None);
        Assert.Equal($"{jobId:D}.pdf", key);

        await using (var stream = await storage.OpenReadAsync(key, CancellationToken.None))
        {
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            Assert.Equal(payload, memory.ToArray());
        }

        await storage.DeleteIfExistsAsync(key, CancellationToken.None);
        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await storage.OpenReadAsync(key, CancellationToken.None));
    }
}
