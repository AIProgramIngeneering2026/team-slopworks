using TeamSlopworks.Application.Diagnostics;

namespace TeamSlopworks.Api.Diagnostics;

public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ICorrelationContext correlationContext)
    {
        using var _ = correlationContext.BeginScope(context.TraceIdentifier);
        await next(context);
    }
}
