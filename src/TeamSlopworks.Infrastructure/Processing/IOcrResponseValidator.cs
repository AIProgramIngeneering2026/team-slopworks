using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Infrastructure.Processing;

public interface IOcrResponseValidator
{
    ToolResult<string> ValidateAndParse(OcrHttpResponse response, string requestedLanguage);
}
