using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using TeamSlopworks.Api.Errors;

namespace TeamSlopworks.Api.Validation;

public interface ICreateJobRequestValidator
{
    Task<CreateJobValidationResult> ValidateAsync(HttpRequest request, CancellationToken cancellationToken);
}

public sealed class CreateJobRequestValidator(IOptions<UploadOptions> options) : ICreateJobRequestValidator
{
    public async Task<CreateJobValidationResult> ValidateAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        var instance = request.Path.Value ?? "/";
        var maxBytes = options.Value.MaxRequestBodyBytes;
        if (request.ContentLength > maxBytes)
        {
            return new(null, ApiProblemResults.PayloadProblem(instance, maxBytes));
        }

        try
        {
            if (request.ContentLength is null && !await BufferWithinLimitAsync(request, maxBytes, cancellationToken))
            {
                return new(null, ApiProblemResults.PayloadProblem(instance, maxBytes));
            }
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return new(null, ApiProblemResults.PayloadProblem(instance, maxBytes));
        }

        if (!request.HasFormContentType ||
            !MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return new(null, ApiProblemResults.MediaTypeProblem(instance));
        }

        var keys = request.Headers["Idempotency-Key"];
        if (keys.Count != 1 || keys[0] is not { Length: >= 1 and <= 128 } key ||
            key.Any(character => character is < '!' or > '~'))
        {
            return InvalidParameters(instance, "Idempotency-Key", "Передайте один ключ из 1–128 печатных ASCII-символов без пробелов.");
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return new(null, ApiProblemResults.PayloadProblem(instance, maxBytes));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return InvalidRequest(instance, "body", "Проверьте структуру multipart/form-data.");
        }

        var files = form.Files.GetFiles("file");
        var parameters = form["parameters"];
        if (files.Count > 1)
        {
            return InvalidRequest(instance, "body", "Передайте только одну часть file.");
        }

        if (parameters.Count > 1)
        {
            return InvalidRequest(instance, "parameters", "Передайте только одну часть parameters.");
        }

        if (form.Keys.Any(name => name != "parameters") || form.Files.Any(file => file.Name != "file"))
        {
            return InvalidParameters(instance, "body", "Допустимы только файл file и текстовое поле parameters.");
        }

        var language = "ru";
        if (parameters.Count == 1)
        {
            try
            {
                using var document = JsonDocument.Parse(parameters.ToString());
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return InvalidRequest(instance, "parameters", "Ожидается объект JSON.");
                }

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!property.NameEquals("language"))
                    {
                        return InvalidParameters(instance, "parameters", "Допустимо только свойство language.");
                    }

                    if (property.Value.ValueKind != JsonValueKind.String ||
                        property.Value.GetString() is not ("ru" or "en"))
                    {
                        return InvalidParameters(instance, "parameters.language", "Допустимые значения: ru и en.");
                    }

                    language = property.Value.GetString()!;
                }
            }
            catch (JsonException)
            {
                return InvalidRequest(instance, "parameters", "Передайте корректный объект JSON.");
            }
        }

        if (files.Count == 0 || files[0].Length == 0)
        {
            return InvalidParameters(instance, "file", "Передайте непустой файл.");
        }

        var file = files[0];
        if (file.Length > maxBytes)
        {
            return new(null, ApiProblemResults.PayloadProblem(instance, maxBytes));
        }

        // ReadFormAsync has already measured the file section in the bounded body.
        var pdfBytes = new byte[file.Length];
        await using var stream = file.OpenReadStream();
        await stream.ReadExactlyAsync(pdfBytes, cancellationToken);
        if (!pdfBytes.AsSpan().StartsWith("%PDF-"u8))
        {
            return new(null, ApiProblemResults.FileFormatProblem(instance));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"lang:{language}\n"));
        hash.AppendData(pdfBytes);
        return new(new(key, language, pdfBytes, Convert.ToHexStringLower(hash.GetHashAndReset())), null);
    }

    private static async Task<bool> BufferWithinLimitAsync(
        HttpRequest request, long maxBytes, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        var start = request.Body.Position;
        var buffer = new byte[8192];
        long total = 0;
        int bytesRead;
        while ((bytesRead = await request.Body.ReadAsync(buffer, cancellationToken)) != 0)
        {
            total += bytesRead;
            if (total > maxBytes)
            {
                return false;
            }
        }

        request.Body.Position = start;
        return true;
    }

    private static CreateJobValidationResult InvalidRequest(string instance, string field, string message) =>
        new(null, ApiProblemResults.Create(400, instance, "invalid_request", "Не удалось разобрать параметры запроса.", field, message));

    private static CreateJobValidationResult InvalidParameters(string instance, string field, string message) =>
        new(null, ApiProblemResults.Create(422, instance, "invalid_parameters", "Неверные параметры обработки.", field, message));
}
