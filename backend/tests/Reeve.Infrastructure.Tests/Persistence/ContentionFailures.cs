using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Reeve.Infrastructure.Tests.Persistence;

internal static class ContentionFailures
{
    public const string Ef10SaveChanges = "ef10-save";
    public const string Ef11SaveChanges = "ef11-save";
    public const string Ef10Query = "ef10-query";
    public const string Ef11Query = "ef11-query";

    public static Exception Of(string shape, string sqlState)
    {
        var postgres = new PostgresException("could not serialize access", "ERROR", "ERROR", sqlState);
        return shape switch
        {
            Ef10SaveChanges => new InvalidOperationException(
                "An exception has been raised that is likely due to a transient failure.",
                new DbUpdateException("An error occurred while saving the entity changes.", postgres)),
            Ef11SaveChanges => new DbUpdateConcurrencyException("An error occurred while saving the entity changes.", postgres),
            Ef10Query => new InvalidOperationException(
                "An exception has been raised that is likely due to a transient failure.", postgres),
            Ef11Query => postgres,
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
    }

    public static Exception ConnectionLost(string shape)
    {
        var npgsql = new NpgsqlException("Exception while reading from stream", new TimeoutException());
        return shape switch
        {
            Ef10SaveChanges => new InvalidOperationException(
                "An exception has been raised that is likely due to a transient failure.",
                new DbUpdateException("An error occurred while saving the entity changes.", npgsql)),
            Ef11SaveChanges => new DbUpdateException("An error occurred while saving the entity changes.", npgsql),
            Ef10Query => new InvalidOperationException(
                "An exception has been raised that is likely due to a transient failure.", npgsql),
            Ef11Query => npgsql,
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
    }
}

internal sealed class FaultingSaveInterceptor : SaveChangesInterceptor
{
    public Exception? Fault { get; set; }

    public int Attempts { get; private set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Fault is null)
        {
            return ValueTask.FromResult(result);
        }

        Attempts++;
        return ValueTask.FromException<InterceptionResult<int>>(Fault);
    }
}
