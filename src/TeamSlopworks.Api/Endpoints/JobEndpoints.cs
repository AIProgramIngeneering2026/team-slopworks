using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamSlopworks.Api.Errors;
using TeamSlopworks.Api.Validation;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Api.Endpoints;

internal static class JobEndpoints
{
    public static void MapJobEndpoints(this WebApplication app)
    {
        app.MapPost("/jobs", CreateAsync);
        app.MapGet("/jobs/{id}", GetAsync);
    }

    private static async Task<IResult> CreateAsync(
        HttpContext context,
        ICreateJobRequestValidator validator,
        IJobRepository repository,
        IFileStorage fileStorage,
        IOptions<UploadOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(context.Request, cancellationToken);
        if (!validation.IsSuccess)
        {
            return ApiProblemResults.FromProblem(validation.Error!);
        }

        var request = validation.Value!;
        var jobId = Guid.NewGuid();
        var logger = loggerFactory.CreateLogger(typeof(JobEndpoints).FullName!);
        string? filePath = null;
        CreateJobStorageResult outcome;
        try
        {
            filePath = await fileStorage.SaveAsync(jobId, request.PdfBytes, cancellationToken);
            outcome = await repository.CreateOrGetIdempotentAsync(
                jobId, request.IdempotencyKey, request.RequestHash, request.Language, filePath, cancellationToken);
        }
        catch (Exception exception)
        {
            if (filePath is not null)
            {
                try
                {
                    // A failed call can leave the commit outcome unknown. Keep the PDF if it cannot be verified.
                    if (await repository.GetByIdAsync(jobId, CancellationToken.None) is null)
                    {
                        await fileStorage.DeleteIfExistsAsync(filePath, CancellationToken.None);
                    }
                }
                catch (Exception cleanupError)
                {
                    logger.LogWarning(cleanupError, "Could not clean up the upload for job {JobId}.", jobId);
                }
            }

            if (!IsStorageUnavailable(exception))
            {
                throw;
            }

            logger.LogWarning(exception, "Storage unavailable while accepting job {JobId}.", jobId);
            return ApiProblemResults.ServiceUnavailable("/jobs");
        }

        if (outcome.Status != CreateJobStorageStatus.Created)
        {
            try
            {
                await fileStorage.DeleteIfExistsAsync(filePath, CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not remove the unused upload for job {JobId}.", jobId);
            }
        }

        if (outcome.Status == CreateJobStorageStatus.IdempotencyConflict)
        {
            return ApiProblemResults.IdempotencyConflict("/jobs");
        }

        var job = outcome.Job!;
        context.Response.Headers.Location = $"/jobs/{job.Id:D}";
        if (outcome.Status == CreateJobStorageStatus.Created)
        {
            SetRetryAfter(context, options.Value);
            return Results.Json(new JobResponse(job.Id, "created"), statusCode: StatusCodes.Status202Accepted);
        }

        return Results.Json(JobResponseMapper.ToResponse(job, job.Job.State));
    }

    private static async Task<IResult> GetAsync(
        string id,
        HttpContext context,
        IJobRepository repository,
        IOptions<UploadOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var instance = context.Request.Path.Value ?? $"/jobs/{id}";
        if (id.Length != 36 || !Guid.TryParseExact(id, "D", out var jobId))
        {
            return ApiProblemResults.BadRequest(instance,
                "Идентификатор задания должен быть корректным UUID.", "id", "Ожидается корректный UUID.");
        }

        JobRecord? job;
        try
        {
            job = await repository.GetByIdAsync(jobId, cancellationToken);
        }
        catch (Exception exception) when (IsStorageUnavailable(exception))
        {
            loggerFactory.CreateLogger(typeof(JobEndpoints).FullName!)
                .LogWarning(exception, "Storage unavailable while reading job {JobId}.", jobId);
            return ApiProblemResults.ServiceUnavailable(instance);
        }

        if (job is null)
        {
            return ApiProblemResults.NotFound(instance, "Задание с указанным id не найдено.");
        }

        var state = job.Job.State;
        if (state.Status is JobStatus.Created or JobStatus.Running)
        {
            SetRetryAfter(context, options.Value);
        }

        return Results.Json(JobResponseMapper.ToResponse(job, state));
    }

    private static void SetRetryAfter(HttpContext context, UploadOptions options) =>
        context.Response.Headers.RetryAfter = options.PollingIntervalSeconds.ToString(CultureInfo.InvariantCulture);

    private static bool IsStorageUnavailable(Exception exception) => exception switch
    {
        IOException or UnauthorizedAccessException => true,
        SqliteException { SqliteErrorCode: 5 or 6 or 8 or 10 or 13 or 14 } => true,
        DbUpdateException { InnerException: SqliteException sqlite } => IsStorageUnavailable(sqlite),
        _ => false
    };
}
