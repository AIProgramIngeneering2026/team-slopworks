using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Api.Errors;

public static class ApiProblemResults
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IResult FromProblem(ApiProblemDetails problem) =>
        Results.Json(problem, JsonOptions, contentType: "application/problem+json", statusCode: problem.Status);

    public static IResult BadRequest(string instance, string detail, string field, string fieldError) =>
        FromProblem(Create(400, instance, "invalid_request", detail, field, fieldError));

    public static IResult NotFound(string instance, string detail) =>
        FromProblem(Create(404, instance, "job_not_found", detail));

    public static IResult SuggestionNotFound(string instance) =>
        FromProblem(Create(404, instance, "suggestion_not_found",
            "Для указанного задания предложение агента не найдено."));

    public static IResult JobNotCompleted(string instance) =>
        FromProblem(Create(409, instance, "job_not_completed",
            "Анализ доступен только для завершённого задания (done или failed)."));

    public static IResult DecisionConflict(string instance) =>
        FromProblem(Create(409, instance, "decision_conflict",
            "По этому предложению уже сохранено другое решение оператора."));

    public static IResult AgentInvalidResponse(string instance) =>
        FromProblem(Create(502, instance, "agent_invalid_response",
            "Ответ агента не прошёл проверку контракта и не был сохранён."));

    public static IResult AgentTimeout(string instance) =>
        FromProblem(Create(504, instance, "agent_timeout",
            "Агент анализа не ответил вовремя."));

    public static IResult IdempotencyConflict(string instance) =>
        FromProblem(Create(409, instance, "idempotency_conflict",
            "Ключ уже использован с другим файлом или параметрами.",
            "Idempotency-Key", "Используйте другой ключ для нового запроса."));

    public static IResult PayloadTooLarge(string instance, long maxBytes) =>
        FromProblem(PayloadProblem(instance, maxBytes));

    public static IResult UnsupportedMediaType(string instance) =>
        FromProblem(MediaTypeProblem(instance));

    public static IResult InvalidParameters(string instance, string detail, string field, string fieldError) =>
        FromProblem(Create(422, instance, "invalid_parameters", detail, field, fieldError));

    public static IResult UnsupportedFileFormat(string instance) =>
        FromProblem(FileFormatProblem(instance));

    public static IResult InternalError(string instance) =>
        FromProblem(Create(500, instance, "internal_error", "Не удалось выполнить запрос."));

    public static IResult ServiceUnavailable(string instance) =>
        FromProblem(Create(503, instance, "service_unavailable", "Сервис временно не может выполнить запрос."));

    public static ApiProblemDetails ToJobFailureProblem(Guid jobId, JobFailure failure)
    {
        var (status, code, detail) = failure.Code switch
        {
            "ocr_timeout" => (504, failure.Code, "OCR не ответил за две попытки."),
            "ocr_invalid_response" => (502, failure.Code, "OCR вернул некорректный ответ."),
            "ocr_unavailable" => (503, failure.Code, "Сервис OCR недоступен."),
            "unreadable_document" => (422, failure.Code, "OCR не может прочитать повреждённый или зашифрованный PDF."),
            "processing_interrupted" => (500, failure.Code, "Обработка прервана перезапуском приложения."),
            _ => (500, "processing_failed", "Не удалось обработать документ.")
        };
        return Create(status, $"/jobs/{jobId}", code, detail);
    }

    internal static ApiProblemDetails PayloadProblem(string instance, long maxBytes) =>
        Create(413, instance, "payload_too_large", "Превышен допустимый размер тела запроса.",
            "file", $"Размер тела запроса должен быть не больше {maxBytes} байт.");

    internal static ApiProblemDetails MediaTypeProblem(string instance) =>
        Create(415, instance, "unsupported_media_type", "Ожидается multipart/form-data.",
            "body", "Передайте файл и параметры как multipart/form-data.");

    internal static ApiProblemDetails FileFormatProblem(string instance) =>
        Create(422, instance, "unsupported_file_format", "Для обработки требуется PDF.",
            "file", "Файл должен начинаться с сигнатуры %PDF-.");

    internal static ApiProblemDetails Create(
        int status, string instance, string code, string detail, string? field = null, string fieldError = "")
    {
        var errors = new Dictionary<string, string[]>();
        if (field is not null)
        {
            errors.Add(field, [fieldError]);
        }

        var title = status switch
        {
            413 => "Content Too Large",
            422 => "Unprocessable Content",
            _ => ReasonPhrases.GetReasonPhrase(status)
        };
        return new("about:blank", title, status, detail, instance, code, errors);
    }
}
