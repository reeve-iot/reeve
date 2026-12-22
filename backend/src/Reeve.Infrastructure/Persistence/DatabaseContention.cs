using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Reeve.Infrastructure.Persistence;

public static class DatabaseContention
{
    public static bool IsSerializationFailureOrDeadlock(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected,
                })
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsDatabaseFault(Exception exception) => FindProviderException<DbException>(exception) is not null;

    public static bool IsDatabaseOutage(Exception exception) =>
        FindProviderException<NpgsqlException>(exception) switch
        {
            PostgresException refused => IsConnectionRefusal(refused.SqlState),
            { IsTransient: true } => true,
            _ => false,
        };

    private static bool IsConnectionRefusal(string sqlState) =>
        sqlState.StartsWith("08", StringComparison.Ordinal)
        || sqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown
            or PostgresErrorCodes.CannotConnectNow or PostgresErrorCodes.TooManyConnections;

    public static TException? FindProviderException<TException>(Exception exception)
        where TException : DbException
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is TException provider)
            {
                return provider;
            }
        }

        return null;
    }

    public static bool IsLostOptimisticRace(Exception exception) =>
        exception is DbUpdateConcurrencyException && !IsSerializationFailureOrDeadlock(exception);
}
