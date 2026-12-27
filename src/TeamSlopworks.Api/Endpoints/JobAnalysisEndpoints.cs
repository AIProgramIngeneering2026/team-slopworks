using System.Text.Json;
using TeamSlopworks.Api.Errors;
using TeamSlopworks.Application.Analysis;
using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Domain;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Api.Endpoints;

public sealed record SuggestionEvidenceResponse(string Field, string Value);

public sealed record AgentSuggestionResponse(
    string Action,
    string Reason,
    IReadOnlyList<SuggestionEvidenceResponse> Evidence,
    double Confidence);

public sealed record OperatorDecisionResponse(
    Guid SuggestionId,
    Guid JobId,
    string Choice,
    string Comment,
    DateTimeOffset DecidedAtUtc);

public sealed record JobAnalysisResponse(
    Guid SuggestionId,
    Guid JobId,
    int AttemptNumber,
    string Status,
    DateTimeOffset CreatedAtUtc,
    AgentSuggestionResponse Suggestion,
    OperatorDecisionResponse? Decision);

internal static class JobAnalysisEndpoints
{
    public static void MapJobAnalysisEndpoints(this WebApplication app)
    {
        app.MapPost("/jobs/{id}/analysis", RequestAnalysisAsync);
        app.MapGet("/jobs/{id}/analysis", GetAnalysisAsync);
        app.MapPost("/jobs/{id}/suggestions/{suggestionId}/decision", SubmitDecisionAsync);
    }

    private static async Task<IResult> RequestAnalysisAsync(
        string id,
        HttpContext context,
        IJobAnalysisService analysisService,
        ICorrelationContext correlationContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var instance = context.Request.Path.Value ?? $"/jobs/{id}/analysis";
        if (!TryParseUuid(id, out var jobId))
        {
            return ApiProblemResults.BadRequest(
                instance,
                "Идентификатор задания должен быть корректным UUID.",
                "id",
                "Ожидается корректный UUID.");
        }

        var correlationId = correlationContext.CorrelationId ?? context.TraceIdentifier;

        RequestAnalysisResult result;
        try
        {
            result = await analysisService.RequestAnalysisAsync(jobId, correlationId, cancellationToken);
        }
        catch (Exception exception) when (DatabaseAvailability.IsUnavailableException(exception))
        {
            loggerFactory.CreateLogger(typeof(JobAnalysisEndpoints).FullName!)
                .LogWarning(exception, "Storage unavailable while analyzing job {JobId}.", jobId);
            return ApiProblemResults.ServiceUnavailable(instance);
        }

        return result.Status switch
        {
            RequestAnalysisStatus.Created when result.Record is not null =>
                Results.Created($"/jobs/{jobId:D}/analysis", ToResponse(result.Record)),
            RequestAnalysisStatus.Existing when result.Record is not null =>
                Results.Json(ToResponse(result.Record), statusCode: StatusCodes.Status200OK),
            RequestAnalysisStatus.JobNotFound =>
                ApiProblemResults.NotFound(instance, "Задание с указанным id не найдено."),
            RequestAnalysisStatus.JobNotCompleted =>
                ApiProblemResults.JobNotCompleted(instance),
            RequestAnalysisStatus.AgentTimeout =>
                ApiProblemResults.AgentTimeout(instance),
            _ => ApiProblemResults.AgentInvalidResponse(instance)
        };
    }

    private static async Task<IResult> GetAnalysisAsync(
        string id,
        HttpContext context,
        IJobAnalysisService analysisService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var instance = context.Request.Path.Value ?? $"/jobs/{id}/analysis";
        if (!TryParseUuid(id, out var jobId))
        {
            return ApiProblemResults.BadRequest(
                instance,
                "Идентификатор задания должен быть корректным UUID.",
                "id",
                "Ожидается корректный UUID.");
        }

        GetAnalysisResult result;
        try
        {
            result = await analysisService.GetAnalysisAsync(jobId, cancellationToken);
        }
        catch (Exception exception) when (DatabaseAvailability.IsUnavailableException(exception))
        {
            loggerFactory.CreateLogger(typeof(JobAnalysisEndpoints).FullName!)
                .LogWarning(exception, "Storage unavailable while reading analysis for job {JobId}.", jobId);
            return ApiProblemResults.ServiceUnavailable(instance);
        }

        return result.Status switch
        {
            GetAnalysisStatus.Found when result.Record is not null =>
                Results.Json(ToResponse(result.Record), statusCode: StatusCodes.Status200OK),
            GetAnalysisStatus.JobNotFound =>
                ApiProblemResults.NotFound(instance, "Задание с указанным id не найдено."),
            _ => ApiProblemResults.SuggestionNotFound(instance)
        };
    }

    private static async Task<IResult> SubmitDecisionAsync(
        string id,
        string suggestionId,
        HttpContext context,
        IJobAnalysisService analysisService,
        ICorrelationContext correlationContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var instance = context.Request.Path.Value ?? $"/jobs/{id}/suggestions/{suggestionId}/decision";
        if (!TryParseUuid(id, out var jobGuid))
        {
            return ApiProblemResults.BadRequest(
                instance,
                "Идентификатор задания должен быть корректным UUID.",
                "id",
                "Ожидается корректный UUID.");
        }

        if (!TryParseUuid(suggestionId, out var suggestionGuid))
        {
            return ApiProblemResults.BadRequest(
                instance,
                "Идентификатор предложения должен быть корректным UUID.",
                "suggestionId",
                "Ожидается корректный UUID.");
        }

        IResult? parseError;
        string choice;
        string comment;
        try
        {
            (parseError, choice, comment) = await ParseDecisionRequestAsync(context.Request, instance, cancellationToken);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return ApiProblemResults.BadRequest(
                instance,
                "Не удалось разобрать тело запроса решения оператора.",
                "body",
                "Ожидается корректный JSON-объект.");
        }

        if (parseError is not null)
        {
            return parseError;
        }

        var correlationId = correlationContext.CorrelationId ?? context.TraceIdentifier;

        SubmitDecisionResult result;
        try
        {
            result = await analysisService.SubmitDecisionAsync(
                jobGuid,
                suggestionGuid,
                choice,
                comment,
                correlationId,
                cancellationToken);
        }
        catch (Exception exception) when (DatabaseAvailability.IsUnavailableException(exception))
        {
            loggerFactory.CreateLogger(typeof(JobAnalysisEndpoints).FullName!)
                .LogWarning(exception, "Storage unavailable while saving decision for job {JobId}.", jobGuid);
            return ApiProblemResults.ServiceUnavailable(instance);
        }

        return result.Status switch
        {
            SubmitDecisionStatus.Saved or SubmitDecisionStatus.IdempotentReplay when result.Record is not null =>
                Results.Json(ToResponse(result.Record), statusCode: StatusCodes.Status200OK),
            SubmitDecisionStatus.JobNotFound =>
                ApiProblemResults.NotFound(instance, "Задание с указанным id не найдено."),
            SubmitDecisionStatus.SuggestionNotFound =>
                ApiProblemResults.SuggestionNotFound(instance),
            SubmitDecisionStatus.Conflict =>
                ApiProblemResults.DecisionConflict(instance),
            _ => ApiProblemResults.InvalidParameters(
                instance,
                "Неверные параметры решения оператора.",
                result.ValidationField ?? "body",
                result.ValidationMessage ?? "Проверьте поля choice и comment.")
        };
    }

    private static async Task<(IResult? Error, string Choice, string Comment)> ParseDecisionRequestAsync(
        HttpRequest request,
        string instance,
        CancellationToken cancellationToken)
    {
        var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (
                    ApiProblemResults.BadRequest(
                        instance,
                        "Тело запроса должно быть JSON-объектом.",
                        "body",
                        "Ожидается JSON-объект с полями choice и comment."),
                    string.Empty,
                    string.Empty);
            }

            var seenProperties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name is not ("choice" or "comment") || !seenProperties.Add(property.Name))
                {
                    return (
                        ApiProblemResults.InvalidParameters(
                            instance,
                            "Передано неизвестное или повторяющееся поле в запросе решения оператора.",
                            "body",
                            "Поля choice и comment должны быть указаны ровно по одному разу."),
                        string.Empty,
                        string.Empty);
                }
            }

            if (!root.TryGetProperty("choice", out var choiceElement) ||
                choiceElement.ValueKind != JsonValueKind.String)
            {
                return (
                    ApiProblemResults.InvalidParameters(
                        instance,
                        "Неверные параметры решения оператора.",
                        "choice",
                        "Поле choice обязательно и должно принимать значение accept или reject."),
                    string.Empty,
                    string.Empty);
            }

            if (!root.TryGetProperty("comment", out var commentElement) ||
                commentElement.ValueKind != JsonValueKind.String)
            {
                return (
                    ApiProblemResults.InvalidParameters(
                        instance,
                        "Неверные параметры решения оператора.",
                        "comment",
                        "Поле comment обязательно и должно быть непустой строкой."),
                    string.Empty,
                    string.Empty);
            }

            return (null, choiceElement.GetString() ?? string.Empty, commentElement.GetString() ?? string.Empty);
        }
    }

    private static bool TryParseUuid(string value, out Guid parsed)
    {
        if (value.Length != 36)
        {
            parsed = Guid.Empty;
            return false;
        }

        return Guid.TryParseExact(value, "D", out parsed);
    }

    private static JobAnalysisResponse ToResponse(JobSuggestionRecord record) =>
        new(
            record.Id,
            record.JobId,
            record.AttemptNumber,
            record.Decision is null ? "awaiting_decision" : "decided",
            record.CreatedAtUtc,
            new AgentSuggestionResponse(
                record.Suggestion.Action,
                record.Suggestion.Reason,
                record.Suggestion.Evidence
                    .Select(item => new SuggestionEvidenceResponse(item.Field, item.Value))
                    .ToList(),
                record.Suggestion.Confidence),
            record.Decision is null
                ? null
                : new OperatorDecisionResponse(
                    record.Decision.SuggestionId,
                    record.Decision.JobId,
                    record.Decision.Choice,
                    record.Decision.Comment,
                    record.Decision.DecidedAtUtc));
}
