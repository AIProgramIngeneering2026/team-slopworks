using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Analysis;
using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Infrastructure.Diagnostics;
using TeamSlopworks.Infrastructure.Files;
using TeamSlopworks.Infrastructure.Persistence;
using TeamSlopworks.Infrastructure.Processing;

namespace TeamSlopworks.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(StorageOptions.SectionName);
        services.Configure<StorageOptions>(section);

        var storageOptions = new StorageOptions();
        section.Bind(storageOptions);

        var connectionString = string.IsNullOrWhiteSpace(storageOptions.ConnectionString)
            ? new StorageOptions().ConnectionString
            : storageOptions.ConnectionString;

        if (IsPostgresProvider(storageOptions.Provider, connectionString))
        {
            services.AddDbContext<PostgresAppDbContext>(options => options.UseNpgsql(connectionString));
            services.AddScoped<AppDbContext>(sp => sp.GetRequiredService<PostgresAppDbContext>());
        }
        else
        {
            EnsureSqliteDirectoryExists(connectionString);
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(connectionString));
        }

        services.AddScoped<IJobRepository, SqliteJobRepository>();
        services.TryAddScoped<IJobSuggestionRepository, JobSuggestionRepository>();
        services.AddSingleton<IFileStorage, LocalFileStorage>();
        services.TryAddSingleton<ICorrelationContext, CorrelationContext>();
        services.TryAddSingleton<IJobEventLogger, JobEventLogger>();
        services.TryAddScoped<IDatabaseReadinessProbe, DatabaseReadinessProbe>();

        return services;
    }

    public static IServiceCollection AddProcessing(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<WorkerOptions>(configuration.GetSection(WorkerOptions.SectionName));
        services.Configure<OcrOptions>(configuration.GetSection(OcrOptions.SectionName));

        services.TryAddSingleton(serviceProvider =>
        {
            var ocrOptions = serviceProvider.GetRequiredService<IOptions<OcrOptions>>().Value;
            return new OcrTimeoutPolicy(
                TimeSpan.FromMilliseconds(ocrOptions.AttemptTimeoutMs),
                TimeSpan.FromMilliseconds(ocrOptions.TotalTimeoutMs));
        });
        services.TryAddSingleton(serviceProvider =>
        {
            var ocrOptions = serviceProvider.GetRequiredService<IOptions<OcrOptions>>().Value;
            return new OcrRetryPolicy(
                ocrOptions.MaxRetries,
                TimeSpan.FromMilliseconds(ocrOptions.RetryDelayMs));
        });
        services.TryAddSingleton<IOcrResponseValidator, OcrResponseValidator>();
        services.TryAddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }));

        // TryAdd keeps the OCR adapter replaceable by a test double.
        services.TryAddSingleton<IOcrAdapter>(serviceProvider =>
        {
            var ocrOptions = serviceProvider.GetRequiredService<IOptions<OcrOptions>>();
            if (string.IsNullOrWhiteSpace(ocrOptions.Value.BaseUrl))
            {
                return new SimplePdfOcrAdapter();
            }

            return ActivatorUtilities.CreateInstance<HttpOcrAdapter>(serviceProvider);
        });
        services.TryAddSingleton<OcrTool>();
        services.TryAddSingleton<StatisticsTool>();
        services.TryAddSingleton<IJobAdvisorResponder, DefaultMockJobAdvisorResponder>();
        services.TryAddSingleton<MockJobAdvisorTool>();
        services.TryAddSingleton<ISuggestionResponseValidator, SuggestionResponseValidator>();
        services.TryAddScoped<IJobAnalysisService, JobAnalysisService>();
        services.TryAddSingleton<IToolRegistry>(serviceProvider =>
        {
            var registry = new ToolRegistry();
            registry.Register(serviceProvider.GetRequiredService<OcrTool>());
            registry.Register(serviceProvider.GetRequiredService<StatisticsTool>());
            registry.Register(serviceProvider.GetRequiredService<MockJobAdvisorTool>());
            return registry;
        });
        services.TryAddSingleton<Dispatcher>();
        services.AddHostedService<JobProcessingWorker>();

        return services;
    }

    public static async Task ApplyDatabaseMigrationsAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await dbContext.Database.MigrateAsync(cancellationToken);
    }

    private static bool IsPostgresProvider(string? provider, string connectionString)
    {
        if (!string.IsNullOrWhiteSpace(provider) &&
            (string.Equals(provider, "Postgres", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(provider, "PostgreSQL", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(provider, "Npgsql", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase) ||
               connectionString.StartsWith("postgres", StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureSqliteDirectoryExists(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var dataSource = builder.DataSource;

        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) ||
            dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
