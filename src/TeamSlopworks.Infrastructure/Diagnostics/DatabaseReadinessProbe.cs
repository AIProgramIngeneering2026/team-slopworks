using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TeamSlopworks.Infrastructure.Persistence;

namespace TeamSlopworks.Infrastructure.Diagnostics;

public sealed class DatabaseReadinessProbe(AppDbContext dbContext) : IDatabaseReadinessProbe
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public async Task<DatabaseProbeResult> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProbeTimeout);

        var connection = dbContext.Database.GetDbConnection();
        var openedHere = false;

        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(timeoutCts.Token);
                openedHere = true;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.CommandTimeout = (int)Math.Ceiling(ProbeTimeout.TotalSeconds);
            _ = await command.ExecuteScalarAsync(timeoutCts.Token);

            return new DatabaseProbeResult(true, "Database is reachable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ResetBrokenNpgsqlStateIfNeeded(ex, connection);
            return new DatabaseProbeResult(false, "Database connection check failed.");
        }
        finally
        {
            if (openedHere && connection.State != ConnectionState.Closed)
            {
                try
                {
                    await connection.CloseAsync();
                }
                catch
                {
                    // Ignore close failures during readiness probing.
                }
            }
        }
    }

    private static void ResetBrokenNpgsqlStateIfNeeded(Exception ex, IDbConnection connection)
    {
        var hasSocketFailure = ex is SocketException || ex.InnerException is SocketException;
        var hasNpgsqlFailure = ex is NpgsqlException || ex.InnerException is NpgsqlException;
        var hasBrokenClosedConnection = connection is NpgsqlConnection { State: ConnectionState.Closed or ConnectionState.Broken };

        if (hasNpgsqlFailure || hasSocketFailure || (hasBrokenClosedConnection && ex is not OperationCanceledException))
        {
            try
            {
                NpgsqlConnection.ClearAllPools();
            }
            catch
            {
                // Pool reset is best-effort; readiness should still report unavailable.
            }
        }
    }
}
