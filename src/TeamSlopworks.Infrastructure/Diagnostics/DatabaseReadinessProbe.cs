using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Infrastructure.Diagnostics;

public sealed class DatabaseReadinessProbe(AppDbContext dbContext) : IDatabaseReadinessProbe
{
    public async Task<DatabaseProbeResult> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            var canConnect = await dbContext.Database.CanConnectAsync(cancellationToken);
            return canConnect
                ? new DatabaseProbeResult(true, "Database connection succeeded.")
                : new DatabaseProbeResult(false, "Database connection failed.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new DatabaseProbeResult(false, "Database is unavailable.");
        }
    }
}
