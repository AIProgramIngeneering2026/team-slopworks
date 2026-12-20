using TeamSlopworks.Infrastructure.Diagnostics;

namespace TeamSlopworks.Api.Endpoints;

internal static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/health/live", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                status = "live",
                checkedAtUtc = DateTimeOffset.UtcNow,
                checks = new
                {
                    process = "ok"
                }
            });
        });

        app.MapGet("/health/ready", async (
            HttpResponse response,
            IDatabaseReadinessProbe probe,
            CancellationToken cancellationToken) =>
        {
            var result = await probe.CheckAsync(cancellationToken);
            response.Headers.CacheControl = "no-store";

            if (result.IsReady)
            {
                return Results.Ok(new
                {
                    status = "ready",
                    checkedAtUtc = DateTimeOffset.UtcNow,
                    checks = new
                    {
                        database = new
                        {
                            status = "ok",
                            detail = result.Detail
                        }
                    }
                });
            }

            return Results.Json(
                new
                {
                    status = "not_ready",
                    checkedAtUtc = DateTimeOffset.UtcNow,
                    checks = new
                    {
                        database = new
                        {
                            status = "unavailable",
                            detail = result.Detail
                        }
                    }
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        });
    }
}
