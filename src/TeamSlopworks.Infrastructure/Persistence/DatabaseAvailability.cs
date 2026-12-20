using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TeamSlopworks.Infrastructure.Persistence;

public static class DatabaseAvailability
{
    public static bool IsUnavailableException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            IOException or UnauthorizedAccessException => true,
            SqliteException { SqliteErrorCode: 5 or 6 or 8 or 10 or 13 or 14 } => true,
            NpgsqlException => true,
            SocketException => true,
            TimeoutException => true,
            DbUpdateException { InnerException: { } inner } => IsUnavailableException(inner),
            InvalidOperationException { InnerException: { } inner } => IsUnavailableException(inner),
            _ => false
        };
    }
}
