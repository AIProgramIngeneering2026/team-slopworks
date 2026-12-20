using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamSlopworks.Infrastructure.Diagnostics;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class DatabaseReadinessProbeTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("slopworks-readiness-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CheckAsync_WhenDatabaseIsReachable_ReturnsReady()
    {
        var dbPath = Path.Combine(_tempDir, "ready.db");
        await using var context = CreateContext($"Data Source={dbPath};Pooling=False");
        await context.Database.EnsureCreatedAsync();

        var probe = new DatabaseReadinessProbe(context);

        var result = await probe.CheckAsync(CancellationToken.None);

        Assert.True(result.IsReady);
        Assert.Equal("Database is reachable.", result.Detail);
    }

    [Fact]
    public async Task CheckAsync_WhenDatabaseIsUnavailable_ReturnsNotReadyWithoutSecrets()
    {
        var blockedPath = Path.Combine(_tempDir, "blocked-db");
        Directory.CreateDirectory(blockedPath); // SQLite cannot open a directory as a DB file.
        var connectionString = $"Data Source={blockedPath};Password=super-secret;Pooling=False";
        await using var context = CreateContext(connectionString);

        var probe = new DatabaseReadinessProbe(context);

        var result = await probe.CheckAsync(CancellationToken.None);

        Assert.False(result.IsReady);
        Assert.Equal("Database connection check failed.", result.Detail);
        Assert.DoesNotContain("super-secret", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(blockedPath, result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAsync_WhenCallerCancels_ThrowsOperationCanceledException()
    {
        var dbPath = Path.Combine(_tempDir, "cancel.db");
        await using var context = CreateContext($"Data Source={dbPath};Pooling=False");
        await context.Database.EnsureCreatedAsync();
        var probe = new DatabaseReadinessProbe(context);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => probe.CheckAsync(cts.Token));
    }

    private static AppDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;
        return new AppDbContext(options);
    }
}
