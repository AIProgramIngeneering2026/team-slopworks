namespace TeamSlopworks.Infrastructure.Diagnostics;

public sealed record DatabaseProbeResult(bool IsReady, string Detail);

public interface IDatabaseReadinessProbe
{
    Task<DatabaseProbeResult> CheckAsync(CancellationToken cancellationToken);
}
