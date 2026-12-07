using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Bootstrap;

public sealed partial class ReplicaBootStateStore(
    IServiceScopeFactory scopeFactory,
    ILogger<ReplicaBootStateStore> logger) : IReplicaBootStateStore
{
    private const string Table = "bootstrap.replica_boot_state";

    public async Task<IReadOnlyList<ReplicaBootStateRow>> ReadAllAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();

        var openedHere = false;
        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken);
                openedHere = true;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT "ReplicaId", "ConsecutiveFailures", "LastSuccessfulBootUtc", "LastFailureUtc", "LastFailureReason", "LastSeenLiveUtc"
                FROM {Table}
                ORDER BY "ReplicaId"
                """;

            var rows = new List<ReplicaBootStateRow>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new ReplicaBootStateRow(
                    reader.GetString(0),
                    reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                    reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
            }

            return rows;
        }
        catch (PostgresException pg) when (IsNotProvisionedYet(pg))
        {
            LogEmptyFleetReported(logger, pg.SqlState);
            return [];
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync();
            }
        }
    }

    public async Task<bool> ResetFailuresAsync(string replicaId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replicaId);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        try
        {
            var affected = await db.Database.ExecuteSqlRawAsync(
                "UPDATE " + Table + " SET \"ConsecutiveFailures\" = 0 WHERE \"ReplicaId\" = {0}",
                [replicaId],
                cancellationToken);
            return affected > 0;
        }
        catch (PostgresException pg) when (IsNotProvisionedYet(pg))
        {
            LogResetSkipped(logger, pg.SqlState);
            return false;
        }
    }

    public async Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replicaId);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        try
        {
            var affected = await db.Database.ExecuteSqlRawAsync(
                "DELETE FROM " + Table + " WHERE \"ReplicaId\" = {0}",
                [replicaId],
                cancellationToken);
            return affected > 0;
        }
        catch (PostgresException pg) when (IsNotProvisionedYet(pg))
        {
            LogRemoveSkipped(logger, pg.SqlState);
            return false;
        }
    }

    public async Task<bool> RemoveIfUnchangedAsync(ReplicaBootStateRow expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        try
        {
            var affected = await db.Database.ExecuteSqlRawAsync(
                "DELETE FROM " + Table + " WHERE \"ReplicaId\" = {0} AND \"ConsecutiveFailures\" = {1} AND \"LastSuccessfulBootUtc\" IS NOT DISTINCT FROM {2} AND \"LastFailureUtc\" IS NOT DISTINCT FROM {3} AND \"LastFailureReason\" IS NOT DISTINCT FROM {4} AND \"LastSeenLiveUtc\" IS NOT DISTINCT FROM {5}",
                new object?[] { expected.ReplicaId, expected.ConsecutiveFailures, expected.LastSuccessfulBootUtc, expected.LastFailureUtc, expected.LastFailureReason, expected.LastSeenLiveUtc },
                cancellationToken);
            return affected > 0;
        }
        catch (PostgresException pg) when (IsNotProvisionedYet(pg))
        {
            LogRemoveSkipped(logger, pg.SqlState);
            return false;
        }
    }

    public async Task MarkSeenLiveAsync(IReadOnlyCollection<string> replicaIds, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        if (replicaIds.Count == 0)
            return;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE " + Table + " SET \"LastSeenLiveUtc\" = {0} WHERE \"ReplicaId\" = ANY({1}) AND (\"LastSeenLiveUtc\" IS NULL OR \"LastSeenLiveUtc\" < {0})",
                new object[] { at, replicaIds.ToArray() },
                cancellationToken);
        }
        catch (PostgresException pg) when (IsNotProvisionedYet(pg))
        {
            LogLivenessNotRecorded(logger, pg.SqlState);
        }
    }

    private static bool IsNotProvisionedYet(PostgresException pg) => pg.SqlState is
        "42P01"
        or "3F000"
        or "3D000"
        or "42703";

    [LoggerMessage(Level = LogLevel.Debug, Message = "Replica boot-state table not provisioned yet ({SqlState}); remove is a no-op.")]
    private static partial void LogRemoveSkipped(ILogger logger, string sqlState);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Replica boot-state table not provisioned yet ({SqlState}); liveness is not recorded.")]
    private static partial void LogLivenessNotRecorded(ILogger logger, string sqlState);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Replica boot-state table not provisioned yet ({SqlState}); reporting an empty fleet.")]
    private static partial void LogEmptyFleetReported(ILogger logger, string sqlState);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Replica boot-state table not provisioned yet ({SqlState}); reset is a no-op.")]
    private static partial void LogResetSkipped(ILogger logger, string sqlState);
}
