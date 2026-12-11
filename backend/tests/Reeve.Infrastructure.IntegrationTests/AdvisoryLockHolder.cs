using Npgsql;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class AdvisoryLockHolder(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public NpgsqlConnection Connection { get; } = connection;
    public NpgsqlTransaction Transaction { get; } = transaction;

    public static async Task<AdvisoryLockHolder> HoldAsync(string connectionString, string name)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@f, 0))", connection, transaction);
        command.Parameters.AddWithValue("f", name);
        await command.ExecuteScalarAsync();
        return new AdvisoryLockHolder(connection, transaction);
    }

    public static async Task WaitForWaiterAsync(string connectionString, Task running)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        for (var attempt = 0; attempt < 200 && !running.IsCompleted; attempt++)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database " +
                "WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = current_database()", connection);
            if ((long)(await command.ExecuteScalarAsync())! > 0) return;
            await Task.Delay(50);
        }

        if (running.IsFaulted)
        {
            await running;
        }

        throw new InvalidOperationException(running.IsCompleted
            ? "The awaited task completed without waiting on an advisory lock."
            : "The awaited task never waited on an advisory lock.");
    }

    public async ValueTask DisposeAsync()
    {
        await Transaction.DisposeAsync();
        await Connection.DisposeAsync();
    }
}
