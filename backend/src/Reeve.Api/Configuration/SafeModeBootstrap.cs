using Microsoft.Extensions.Configuration;
using Npgsql;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.HostWindow;

namespace Reeve.Api.Configuration;

internal static class SafeModeBootstrap
{
    private const string ReplicaIdKey = "replicaId";

    private const string ReplicaBootStateTable = "bootstrap.replica_boot_state";

    private const int ReasonColumnLength = 500;

    public static string ResolveReplicaId(IConfiguration configuration)
        => ReplicaIdResolver.Require(configuration);

    public static async Task<BootState> ReadBootStateAtStartupAsync(IConfiguration configuration)
    {
        var replicaId = ResolveReplicaId(configuration);
        var connectionString = configuration.GetConnectionString("PrimaryDatabase");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return BootState.Fresh;
        }

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 5;
            cmd.CommandText = $"""
                SELECT
                  "ConsecutiveFailures",
                  "LastSuccessfulBootUtc",
                  "LastFailureUtc",
                  "LastFailureReason"
                FROM {ReplicaBootStateTable}
                WHERE "ReplicaId" = @replicaId
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue(ReplicaIdKey, replicaId);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                var state = new BootState(
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
                    reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3));
                await reader.CloseAsync();
                await StampBootAttemptAsync(connection, replicaId);
                return state;
            }
        }
        catch (Exception ex)
        {
            if (!IsExpectedMissingBootState(ex))
            {
                Console.Error.WriteLine($"[safe-mode] DB boot-state read failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return BootState.Fresh;
    }

    private static async Task StampBootAttemptAsync(NpgsqlConnection connection, string replicaId)
    {
        try
        {
            await using var stamp = connection.CreateCommand();
            stamp.CommandTimeout = 5;
            stamp.CommandText = $"""UPDATE {ReplicaBootStateTable} SET "LastSeenLiveUtc" = now() WHERE "ReplicaId" = @replicaId""";
            stamp.Parameters.AddWithValue(ReplicaIdKey, replicaId);
            await stamp.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
        }
    }

    public static Task<int?> RecordBootFailureAsync(IConfiguration configuration, string reason)
        => WriteAsync<int>(configuration, async (connection, replicaId, now) =>
        {
            reason = FitReasonColumn(reason);
            int failures;
            await using (var replicaCmd = connection.CreateCommand())
            {
                replicaCmd.CommandTimeout = 5;
                replicaCmd.CommandText = $"""
                    INSERT INTO {ReplicaBootStateTable} AS b
                        ("ReplicaId", "ConsecutiveFailures", "LastFailureUtc", "LastFailureReason")
                    VALUES (@replicaId, 1, @now, @reason)
                    ON CONFLICT ("ReplicaId") DO UPDATE SET
                        "ConsecutiveFailures" = b."ConsecutiveFailures" + 1,
                        "LastFailureUtc" = EXCLUDED."LastFailureUtc",
                        "LastFailureReason" = EXCLUDED."LastFailureReason"
                    RETURNING "ConsecutiveFailures"
                    """;
                replicaCmd.Parameters.AddWithValue(ReplicaIdKey, replicaId);
                replicaCmd.Parameters.AddWithValue("now", now);
                replicaCmd.Parameters.AddWithValue("reason", reason);
                failures = Convert.ToInt32(await replicaCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            }

            await UpdateSingletonAsync(connection, """
                UPDATE bootstrap.boot_state
                   SET "ConsecutiveFailures" = @failures, "LastFailureUtc" = @now, "LastFailureReason" = @reason
                 WHERE "Singleton" = true
                """, ("failures", failures), ("now", now), ("reason", reason));
            return (int?)failures;
        });

    public static async Task<bool> RecordRefusalAsync(IConfiguration configuration, string reason)
        => await WriteAsync<bool>(configuration, async (connection, replicaId, now) =>
        {
            reason = BootRefusal.ReasonPrefix + reason;
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 5;
            cmd.CommandText = $"""
                INSERT INTO {ReplicaBootStateTable} AS b ("ReplicaId", "ConsecutiveFailures", "LastFailureUtc", "LastFailureReason")
                VALUES (@replicaId, 0, @now, @reason)
                ON CONFLICT ("ReplicaId") DO UPDATE SET
                    "LastFailureUtc" = EXCLUDED."LastFailureUtc",
                    "LastFailureReason" = EXCLUDED."LastFailureReason"
                """;
            cmd.Parameters.AddWithValue(ReplicaIdKey, replicaId);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("reason", FitReasonColumn(reason));
            await cmd.ExecuteNonQueryAsync();
            return (bool?)true;
        }) ?? false;

    public static async Task<bool> RecordSuccessfulBootAsync(IConfiguration configuration)
        => await WriteAsync<bool>(configuration, async (connection, replicaId, now) =>
        {
            await using (var replicaCmd = connection.CreateCommand())
            {
                replicaCmd.CommandTimeout = 5;
                replicaCmd.CommandText = $"""
                    INSERT INTO {ReplicaBootStateTable} ("ReplicaId", "ConsecutiveFailures", "LastSuccessfulBootUtc")
                    VALUES (@replicaId, 0, @now)
                    ON CONFLICT ("ReplicaId") DO UPDATE SET
                        "ConsecutiveFailures" = 0,
                        "LastSuccessfulBootUtc" = EXCLUDED."LastSuccessfulBootUtc"
                    """;
                replicaCmd.Parameters.AddWithValue(ReplicaIdKey, replicaId);
                replicaCmd.Parameters.AddWithValue("now", now);
                await replicaCmd.ExecuteNonQueryAsync();
            }

            await UpdateSingletonAsync(connection, """
                UPDATE bootstrap.boot_state
                   SET "ConsecutiveFailures" = 0, "LastSuccessfulBootUtc" = @now
                 WHERE "Singleton" = true
                """, ("now", now));
            return (bool?)true;
        }) ?? false;

    private static string FitReasonColumn(string reason)
        => reason.Length <= ReasonColumnLength ? reason : reason[..ReasonColumnLength];

    private static async Task<T?> WriteAsync<T>(IConfiguration configuration, Func<NpgsqlConnection, string, DateTimeOffset, Task<T?>> write)
        where T : struct
    {
        var connectionString = configuration.GetConnectionString("PrimaryDatabase");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Console.Error.WriteLine("[safe-mode] Boot state not recorded: no PrimaryDatabase connection string.");
            return null;
        }

        var replicaId = ResolveReplicaId(configuration);
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            return await write(connection, replicaId, DateTimeOffset.UtcNow);
        }
        catch (PostgresException pg) when (IsExpectedMissingBootState(pg))
        {
            Console.Error.WriteLine(pg.SqlState == PostgresErrorCodes.InvalidCatalogName
                ? $"[safe-mode] Boot state not recorded: the configured database does not exist ({pg.SqlState})."
                : $"[safe-mode] Boot state not recorded: the replica boot-state table is not provisioned yet ({pg.SqlState}).");
        }
        catch (Exception ex) when (
            ex is NpgsqlException
            || ex is System.Net.Sockets.SocketException
            || ex is TimeoutException
            || ex is InvalidOperationException)
        {
            Console.Error.WriteLine(
                $"[safe-mode] Boot state not recorded: the database did not take the write ({ex.GetType().Name}: {ex.Message}).");
        }

        return null;
    }

    private static async Task UpdateSingletonAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 5;
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value);
            }
            await cmd.ExecuteNonQueryAsync();
        }
        catch (PostgresException pg) when (IsExpectedMissingBootState(pg))
        {
        }
    }

    private static bool IsExpectedMissingBootState(Exception ex) =>
        ex is PostgresException pg && pg.SqlState is
            "42P01"
            or "3F000"
            or "3D000"
            or "42703";
}
