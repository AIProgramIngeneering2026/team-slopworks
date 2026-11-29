using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Options;
using TeamSlopworks.Api.Validation;

namespace TeamSlopworks.Api.Errors;

public sealed class ApiExceptionHandler(IOptions<UploadOptions> options) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var instance = httpContext.Request.Path.Value ?? "/";
        var result = exception switch
        {
            BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } =>
                ApiProblemResults.PayloadTooLarge(instance, options.Value.MaxRequestBodyBytes),
            BadHttpRequestException => ApiProblemResults.BadRequest(instance,
                "Не удалось разобрать тело запроса.", "body", "Проверьте формат тела запроса."),
            _ => ApiProblemResults.InternalError(instance)
        };

        await result.ExecuteAsync(httpContext);
        return true;
    }
}
