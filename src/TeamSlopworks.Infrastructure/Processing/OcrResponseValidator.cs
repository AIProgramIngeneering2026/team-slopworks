using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Infrastructure.Processing;

public sealed class OcrResponseValidator : IOcrResponseValidator
{
    public ToolResult<string> ValidateAndParse(OcrHttpResponse response, string requestedLanguage)
    {
        ArgumentNullException.ThrowIfNull(response);

        return response.StatusCode switch
        {
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout =>
                Failure("ocr_timeout", "OCR service timed out."),
            HttpStatusCode.UnprocessableEntity =>
                Failure("unreadable_document", "OCR service rejected the document as unreadable."),
            HttpStatusCode.OK => ValidateSuccessResponse(response, requestedLanguage),
            _ when (int)response.StatusCode is >= 500 and < 600 =>
                Failure("ocr_unavailable", $"OCR service returned HTTP {(int)response.StatusCode}."),
            _ => Failure("ocr_invalid_response", $"OCR service returned unexpected HTTP {(int)response.StatusCode}.")
        };
    }

    private static ToolResult<string> ValidateSuccessResponse(OcrHttpResponse response, string requestedLanguage)
    {
        if (!MediaTypeHeaderValue.TryParse(response.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return Failure("ocr_invalid_response", "OCR response Content-Type must be application/json.");
        }

        if (response.ContractVersion?.Trim() != "1")
        {
            return Failure("ocr_invalid_response", "OCR response X-Ocr-Contract-Version must be 1.");
        }

        return ParseSuccessBody(response.Body, requestedLanguage);
    }

    private static ToolResult<string> ParseSuccessBody(string body, string requestedLanguage)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Failure("ocr_invalid_response", "OCR response body must be a JSON object.");
            }

            if (!root.TryGetProperty("status", out var status) ||
                status.ValueKind != JsonValueKind.String ||
                !status.ValueEquals("ok"u8))
            {
                return Failure("ocr_invalid_response", "OCR response JSON 'status' must be the string 'ok'.");
            }

            if (!root.TryGetProperty("pageCount", out var pageCount) || !IsPositiveInteger(pageCount))
            {
                return Failure("ocr_invalid_response", "OCR response JSON 'pageCount' must be a positive integer.");
            }

            if (!root.TryGetProperty("language", out var language) ||
                language.ValueKind != JsonValueKind.String ||
                !string.Equals(language.GetString(), requestedLanguage, StringComparison.OrdinalIgnoreCase))
            {
                return Failure("ocr_invalid_response", "OCR response JSON 'language' must match the requested language.");
            }

            if (!root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            {
                return Failure("ocr_invalid_response", "OCR response JSON does not contain a valid 'text' string.");
            }

            return new ToolResult<string>.Success(text.GetString()!);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // JsonDocument can defer validation of escaped Unicode until a string is read.
            return Failure("ocr_invalid_response", "OCR response body is not valid JSON.");
        }
    }

    private static bool IsPositiveInteger(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        var number = value.GetRawText().AsSpan();
        return number[0] is >= '1' and <= '9' && !number.ContainsAny('.', 'e', 'E');
    }

    private static ToolResult<string> Failure(string code, string message) =>
        new ToolResult<string>.Failure(new ToolError(code, message));
}
