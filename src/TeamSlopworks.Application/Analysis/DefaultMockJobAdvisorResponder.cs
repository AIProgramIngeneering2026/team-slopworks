using System.Globalization;
using System.Text.Json;
using TeamSlopworks.Application.Tools;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Analysis;

public sealed class DefaultMockJobAdvisorResponder : IJobAdvisorResponder
{
    public Task<ToolResult<string>> RespondAsync(JobAnalysisToolInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(input);

        var payload = BuildPayload(input);
        var json = JsonSerializer.Serialize(payload);
        return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success(json));
    }

    private static object BuildPayload(JobAnalysisToolInput input)
    {
        if (string.Equals(input.Status, "done", StringComparison.Ordinal))
        {
            var wordCount = input.WordCount ?? 0;
            if (wordCount > 0)
            {
                return new
                {
                    action = SuggestionActions.AcceptResult,
                    reason = $"Распознавание завершилось успешно, извлечён непустой текст ({wordCount.ToString(CultureInfo.InvariantCulture)} слов).",
                    evidence = new object[]
                    {
                        new { field = "status", value = "done" },
                        new { field = "word_count", value = wordCount.ToString(CultureInfo.InvariantCulture) }
                    },
                    confidence = 0.9
                };
            }

            return new
            {
                action = SuggestionActions.ManualQualityCheck,
                reason = "Обработка завершилась со статусом done, но распознанный текст пуст (word_count = 0). Требуется ручная проверка качества скана.",
                evidence = new object[]
                {
                    new { field = "status", value = "done" },
                    new { field = "word_count", value = "0" }
                },
                confidence = 0.85
            };
        }

        var errorCode = string.IsNullOrWhiteSpace(input.ErrorCode) ? "processing_failed" : input.ErrorCode;
        var (action, reason, confidence) = errorCode switch
        {
            "ocr_timeout" or "ocr_unavailable" => (
                SuggestionActions.CheckOcrProvider,
                "Внешний OCR-сервис не ответил или недоступен. Перед повторной отправкой документа сверьте статус и журнал OCR-провайдера.",
                0.85),
            "unreadable_document" => (
                SuggestionActions.RequestBetterPdf,
                "OCR отклонил повреждённый или зашифрованный PDF. Запросите корректный файл у отправителя.",
                0.95),
            _ => (
                SuggestionActions.EscalatePipelineError,
                "Обнаружен сбой конвейера или некорректный ответ OCR. Передайте инцидент команде сопровождения.",
                0.8)
        };

        return new
        {
            action,
            reason,
            evidence = new object[]
            {
                new { field = "status", value = "failed" },
                new { field = "error_code", value = errorCode }
            },
            confidence
        };
    }
}
