using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Processing;
using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Infrastructure.Processing;

public sealed class HttpOcrAdapter : IOcrAdapter
{
    private const string RecognizeRelativePath = "v1/ocr/recognize";
    private const string LanguageHeaderName = "X-Ocr-Language";
    private const string ContractVersionHeaderName = "X-Ocr-Contract-Version";

    private readonly HttpClient _httpClient;
    private readonly IOcrResponseValidator _validator;
    private readonly OcrTimeoutPolicy _timeoutPolicy;
    private readonly Uri _endpoint;

    public HttpOcrAdapter(
        HttpClient httpClient,
        IOptions<OcrOptions> options,
        IOcrResponseValidator validator,
        OcrTimeoutPolicy timeoutPolicy)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(timeoutPolicy);

        var rawBaseUrl = options.Value.BaseUrl;
        if (string.IsNullOrWhiteSpace(rawBaseUrl))
        {
            throw new ArgumentException("Ocr:BaseUrl must be configured for HttpOcrAdapter.", nameof(options));
        }

        var normalizedBaseUrl = rawBaseUrl.EndsWith('/') ? rawBaseUrl : $"{rawBaseUrl}/";
        if (!Uri.TryCreate(normalizedBaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Ocr:BaseUrl '{rawBaseUrl}' must be a valid HTTP or HTTPS URI.", nameof(options));
        }

        _httpClient = httpClient;
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _validator = validator;
        _timeoutPolicy = timeoutPolicy;
        _endpoint = new Uri(baseUri, RecognizeRelativePath);
    }

    public async Task<ToolResult<string>> RecognizeAsync(
        Stream pdfStream,
        string language,
        CancellationToken cancellationToken)
    {
        if (pdfStream is null || !pdfStream.CanRead)
        {
            return Failure("unreadable_document", "The PDF stream is not readable.");
        }

        using var buffer = new MemoryStream();
        await pdfStream.CopyToAsync(buffer, cancellationToken);
        var payload = buffer.ToArray();

        return await _timeoutPolicy.ExecuteAttemptAsync(
            async attemptCt =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
                var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                request.Content = content;
                request.Headers.TryAddWithoutValidation(LanguageHeaderName, language);

                try
                {
                    using var response = await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        attemptCt);
                    var body = await response.Content.ReadAsStringAsync(attemptCt);
                    var contentType = response.Content.Headers.ContentType?.ToString();
                    var contractVersion = response.Headers.TryGetValues(ContractVersionHeaderName, out var values)
                        ? string.Join(",", values)
                        : null;

                    var httpResponse = new OcrHttpResponse(
                        response.StatusCode,
                        contentType,
                        contractVersion,
                        body);

                    return _validator.ValidateAndParse(httpResponse, language);
                }
                catch (HttpRequestException)
                {
                    return Failure("ocr_unavailable", "OCR service is unavailable.");
                }
            },
            cancellationToken);
    }

    private static ToolResult<string> Failure(string code, string message) =>
        new ToolResult<string>.Failure(new ToolError(code, message));
}
