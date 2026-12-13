using System.Net;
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
            HttpStatusCode.OK => ParseSuccessBody(response.Body),
            _ => Failure("ocr_unavailable", $"OCR service returned HTTP {(int)response.StatusCode}.")
        };
    }

    private static ToolResult<string> ParseSuccessBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("text", out var textElement) ||
                textElement.ValueKind != JsonValueKind.String)
            {
                return Failure("ocr_invalid_response", "OCR response JSON does not contain a valid 'text' string.");
            }

            return new ToolResult<string>.Success(textElement.GetString()!);
        }
        catch (JsonException)
        {
            return Failure("ocr_invalid_response", "OCR response body is not valid JSON.");
        }
    }

    private static ToolResult<string> Failure(string code, string message) =>
        new ToolResult<string>.Failure(new ToolError(code, message));
}
