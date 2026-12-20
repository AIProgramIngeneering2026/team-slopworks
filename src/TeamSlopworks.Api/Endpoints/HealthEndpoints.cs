using TeamSlopworks.Infrastructure.Diagnostics;

namespace TeamSlopworks.Api.Endpoints;

internal static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));

        app.MapGet("/health/ready", async (IDatabaseReadinessProbe probe, CancellationToken cancellationToken) =>
        {
            var result = await probe.CheckAsync(cancellationToken);
            if (result.IsReady)
            {
                return Results.Ok(new { status = "ready", database = result.Detail });
            }

            return Results.Json(
                new { status = "not_ready", database = result.Detail },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        });
    }
}
