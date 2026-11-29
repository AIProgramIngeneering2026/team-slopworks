using System.Text;
using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Infrastructure.Processing;

/// <summary>
/// Deterministic OCR adapter for the prototype: the service works after
/// <c>dotnet run</c> without an external OCR server and can be replaced in tests.
/// </summary>
public sealed class SimplePdfOcrAdapter : IOcrAdapter
{
    private static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();

    public async Task<ToolResult<string>> RecognizeAsync(
        Stream pdfStream,
        string language,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdfStream);

        if (!pdfStream.CanRead)
        {
            return Failure("unreadable_document", "The PDF stream is not readable.");
        }

        using var buffer = new MemoryStream();
        await pdfStream.CopyToAsync(buffer, cancellationToken);
        var content = buffer.ToArray();

        if (content.Length < PdfSignature.Length ||
            !content.AsSpan(0, PdfSignature.Length).SequenceEqual(PdfSignature))
        {
            return Failure("unreadable_document", "The document does not contain a PDF signature.");
        }

        var text = ExtractText(Encoding.UTF8.GetString(content));
        return new ToolResult<string>.Success(
            text.Length == 0 ? $"Recognized PDF content ({language})" : text);
    }

    private static string ExtractText(string content)
    {
        var result = new StringBuilder();
        for (var index = 0; index < content.Length; index++)
        {
            if (content[index] != '(')
            {
                continue;
            }

            var segment = new StringBuilder();
            index++;
            while (index < content.Length && content[index] != ')')
            {
                if (content[index] == '\\' && index + 1 < content.Length)
                {
                    index++;
                    segment.Append(content[index] switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => content[index]
                    });
                }
                else
                {
                    segment.Append(content[index]);
                }

                index++;
            }

            if (index < content.Length && segment.Length > 0)
            {
                result.Append(segment).Append(' ');
            }
        }

        return result.ToString().Trim();
    }

    private static ToolResult<string> Failure(string code, string message) =>
        new ToolResult<string>.Failure(new ToolError(code, message));
}
