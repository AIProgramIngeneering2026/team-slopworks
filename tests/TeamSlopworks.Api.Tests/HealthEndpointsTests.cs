using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamSlopworks.Infrastructure.Diagnostics;

namespace TeamSlopworks.Api.Tests;

public sealed class HealthEndpointsTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("slopworks-health-");

    public void Dispose()
    {
        _directory.Delete(recursive: true);
    }

    [Fact]
    public async Task HealthEndpoints_WhenDatabaseIsReachable_ReturnLiveAndReady()
    {
        await using var factory = new HealthFactory(_directory.FullName);
        using var client = factory.CreateClient();

        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("no-store", live.Headers.CacheControl?.ToString());
        using (var liveDoc = JsonDocument.Parse(await live.Content.ReadAsStringAsync()))
        {
            var root = liveDoc.RootElement;
            Assert.Equal("live", root.GetProperty("status").GetString());
            Assert.Equal("ok", root.GetProperty("checks").GetProperty("process").GetString());
            Assert.True(root.TryGetProperty("checkedAtUtc", out var checkedAt));
            Assert.NotEqual(default, checkedAt.GetDateTimeOffset());
        }

        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("no-store", ready.Headers.CacheControl?.ToString());
        using (var readyDoc = JsonDocument.Parse(await ready.Content.ReadAsStringAsync()))
        {
            var root = readyDoc.RootElement;
            Assert.Equal("ready", root.GetProperty("status").GetString());
            var db = root.GetProperty("checks").GetProperty("database");
            Assert.Equal("ok", db.GetProperty("status").GetString());
            Assert.Equal("Database is reachable.", db.GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task HealthReady_TransitionsWithDatabaseAvailability_WithoutRestartingApp()
    {
        var probe = new ToggleableDatabaseReadinessProbe();
        await using var factory = new HealthFactory(_directory.FullName, probe);
        using var client = factory.CreateClient();

        // 1) DB available
        probe.SetReady(true, "Database is reachable.");
        using (var ready1 = await client.GetAsync("/health/ready"))
        using (var live1 = await client.GetAsync("/health/live"))
        {
            Assert.Equal(HttpStatusCode.OK, ready1.StatusCode);
            Assert.Equal("ready", (await ReadJsonAsync(ready1)).RootElement.GetProperty("status").GetString());
            Assert.Equal(HttpStatusCode.OK, live1.StatusCode);
            Assert.Equal("live", (await ReadJsonAsync(live1)).RootElement.GetProperty("status").GetString());
        }

        // 2) DB stopped/unavailable
        probe.SetReady(false, "Database connection check failed.");
        using (var ready2 = await client.GetAsync("/health/ready"))
        using (var live2 = await client.GetAsync("/health/live"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready2.StatusCode);
            Assert.Equal("no-store", ready2.Headers.CacheControl?.ToString());
            using var doc = await ReadJsonAsync(ready2);
            var root = doc.RootElement;
            Assert.Equal("not_ready", root.GetProperty("status").GetString());
            var db = root.GetProperty("checks").GetProperty("database");
            Assert.Equal("unavailable", db.GetProperty("status").GetString());
            Assert.Equal("Database connection check failed.", db.GetProperty("detail").GetString());

            Assert.Equal(HttpStatusCode.OK, live2.StatusCode);
            using var liveDoc = await ReadJsonAsync(live2);
            Assert.Equal("live", liveDoc.RootElement.GetProperty("status").GetString());
        }

        // 3) DB available again (same app instance/factory)
        probe.SetReady(true, "Database is reachable.");
        using (var ready3 = await client.GetAsync("/health/ready"))
        {
            Assert.Equal(HttpStatusCode.OK, ready3.StatusCode);
            using var doc = await ReadJsonAsync(ready3);
            Assert.Equal("ready", doc.RootElement.GetProperty("status").GetString());
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(json);
    }

    private sealed class ToggleableDatabaseReadinessProbe : IDatabaseReadinessProbe
    {
        private volatile ProbeState _state = new(true, "Database is reachable.");

        public void SetReady(bool isReady, string detail)
        {
            _state = new ProbeState(isReady, detail);
        }

        public Task<DatabaseProbeResult> CheckAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = _state;
            return Task.FromResult(new DatabaseProbeResult(state.IsReady, state.Detail));
        }

        private sealed record ProbeState(bool IsReady, string Detail);
    }

    private sealed class HealthFactory(string directory, IDatabaseReadinessProbe? probe = null)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Storage:ConnectionString",
                $"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            builder.UseSetting("Storage:FilesDirectory", Path.Combine(directory, "files"));
            builder.UseSetting("Worker:Enabled", "false");

            if (probe is not null)
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDatabaseReadinessProbe>();
                    services.AddScoped<IDatabaseReadinessProbe>(_ => probe);
                });
            }
        }
    }
}
