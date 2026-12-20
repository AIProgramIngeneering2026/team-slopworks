using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Infrastructure.Processing;

/// <summary>
/// Polls the database for created jobs and runs them through the dispatcher.
/// Every iteration uses its own scope so the scoped repository and file storage
/// never outlive a single processed job.
/// </summary>
public sealed class JobProcessingWorker(
    IServiceScopeFactory scopeFactory,
    Dispatcher dispatcher,
    IOptions<WorkerOptions> options,
    ILogger<JobProcessingWorker> logger,
    OcrTimeoutPolicy? timeoutPolicy = null,
    OcrRetryPolicy? retryPolicy = null,
    ICorrelationContext? correlationContext = null,
    IJobEventLogger? jobEventLogger = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        try
        {
            await using (var recoveryScope = scopeFactory.CreateAsyncScope())
            {
                var repository = recoveryScope.ServiceProvider.GetRequiredService<IJobRepository>();
                var recovered = await repository.RecoverInterruptedJobsAsync(stoppingToken);
                if (recovered > 0)
                {
                    logger.LogInformation("Recovered {Count} interrupted jobs on startup.", recovered);
                }
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
                var fileStorage = scope.ServiceProvider.GetRequiredService<IFileStorage>();

                JobRecord? record;
                try
                {
                    record = await repository.TryClaimNextCreatedJobAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Could not claim the next job.");
                    await DelayAsync(stoppingToken);
                    continue;
                }

                if (record is null)
                {
                    await DelayAsync(stoppingToken);
                    continue;
                }

                try
                {
                    using var correlationScope = correlationContext?.BeginScope(record.CreationCorrelationId, record.Id);
                    jobEventLogger?.LogJobStarted(record.Id, record.CreationCorrelationId, record.Language);

                    var plan = DocumentProcessingPlan.Create(
                        cancellationToken => fileStorage.OpenReadAsync(record.FilePath, cancellationToken),
                        record.Language,
                        timeoutPolicy: timeoutPolicy,
                        retryPolicy: retryPolicy);
                    await dispatcher.RunAsync(record.Job, plan, stoppingToken);
                    await repository.SaveJobOutcomeAsync(record, stoppingToken);

                    var state = record.Job.State;
                    if (state.Status == JobStatus.Done && state.Result is not null)
                    {
                        jobEventLogger?.LogJobCompleted(
                            record.Id,
                            record.CreationCorrelationId,
                            state.Result.WordCount,
                            state.Result.CharacterCount);
                    }
                    else if (state.Status == JobStatus.Failed)
                    {
                        jobEventLogger?.LogJobFailed(
                            record.Id,
                            record.CreationCorrelationId,
                            state.Failure?.Code ?? "processing_failed",
                            state.Failure?.Detail ?? state.ErrorReason);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    logger.LogInformation("Job {JobId} was interrupted by shutdown.", record.Id);
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Job {JobId} could not be finalized.", record.Id);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Background worker stopped.");
        }
    }

    private async Task DelayAsync(CancellationToken stoppingToken)
    {
        var interval = Math.Max(1, options.Value.PollIntervalMs);
        try
        {
            await Task.Delay(interval, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
