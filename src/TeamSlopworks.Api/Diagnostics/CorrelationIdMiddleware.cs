using System.Text.RegularExpressions;
using TeamSlopworks.Application.Diagnostics;
using TeamSlopworks.Infrastructure.Diagnostics;

namespace TeamSlopworks.Api.Diagnostics;

public sealed partial class CorrelationIdMiddleware(
    RequestDelegate next,
    ILogger<CorrelationIdMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, ICorrelationContext correlationContext)
    {
        const string header = "X-Correlation-Id";
        var values = context.Request.Headers[header];
        var supplied = values.Count == 1 ? values[0] : null;
        var correlationId = supplied is { Length: >= 1 and <= 64 } &&
                            AllowedId().IsMatch(supplied) &&
                            string.Equals(LogRedactor.Sanitize(supplied), supplied, StringComparison.Ordinal)
            ? supplied
            : Guid.NewGuid().ToString("N");

        context.Response.OnStarting(() =>
        {
            context.Response.Headers[header] = correlationId;
            return Task.CompletedTask;
        });

        using var correlationScope = correlationContext.BeginScope(correlationId);
        using var logScope = logger.BeginScope(
            new Dictionary<string, object?> { ["correlation_id"] = correlationId });
        var completed = false;
        try
        {
            await next(context);
            completed = true;
        }
        finally
        {
            var status = completed || context.Response.HasStarted
                ? context.Response.StatusCode
                : StatusCodes.Status500InternalServerError;
            // Route templates are application-defined; raw paths and query strings are user input.
            var path = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(unmatched)";
            var method = context.Request.Method;
            var safeMethod = method is "GET" or "POST" or "HEAD" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" or "CONNECT" or "TRACE"
                ? method
                : "(other)";
            logger.LogInformation(
                "HTTP request completed: {operation} {http_method} {http_path} {http_status} {correlation_id} {outcome}",
                "http.request", safeMethod, path, status, correlationId, status < 400 ? "succeeded" : "failed");
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex AllowedId();
}
