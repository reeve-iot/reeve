using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.EntityFrameworkCore.AdvisoryLocks;

namespace Reeve.Infrastructure.OrleansStore;

public sealed partial class OrleansStoreInstaller(IOptions<OrleansDatabaseOptions> options, ILogger<OrleansStoreInstaller> logger)
{
    private const string VersionTable = "reeve_orleans_store";

    private static readonly AdvisoryLockKey InstallLock = AdvisoryLockKey.FromHashedText("reeve.orleans-store.install");

    public Task<OrleansStoreAction> EnsureAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync(StoreVersion.Current, cancellationToken);

    public async Task<OrleansStoreAction> EnsureAsync(StoreVersion expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await transaction.AdvisoryXactLockAsync(InstallLock, cancellationToken: cancellationToken).ConfigureAwait(false);

        var found = await ReadVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var action = OrleansStoreDecision.Decide(found, expected);
        await ApplyAsync(action, connection, transaction, expected, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        LogDecision(logger, action, found?.Value ?? "none", expected.Value);
        return action;
    }

    public Task VerifyAsync(CancellationToken cancellationToken = default) =>
        VerifyAsync(StoreVersion.Current, cancellationToken);

    public async Task VerifyAsync(StoreVersion expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var found = await ReadVersionAsync(connection, null, cancellationToken).ConfigureAwait(false);
        _ = OrleansStoreDecision.Decide(found, expected) switch
        {
            OrleansStoreAction.Keep => true,
            _ => throw new InvalidOperationException(
                $"The Orleans store is at version '{found?.Value ?? "none"}' but this build needs '{expected.Value}'. "
                + "Run the migration job (--migrate-only) or start one replica with Database:Startup:RunMigrationsOnStartup "
                + "enabled so that it installs the store."),
        };
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(options.Value.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static Task ApplyAsync(
        OrleansStoreAction action,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StoreVersion expected,
        CancellationToken cancellationToken) => action switch
    {
        OrleansStoreAction.Keep => Task.CompletedTask,
        OrleansStoreAction.Install => InstallAsync(connection, transaction, expected, cancellationToken),
        OrleansStoreAction.Recreate => RecreateAsync(connection, transaction, expected, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static async Task RecreateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StoreVersion expected, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, "DROP SCHEMA public CASCADE; CREATE SCHEMA public;", cancellationToken)
            .ConfigureAwait(false);
        await InstallAsync(connection, transaction, expected, cancellationToken).ConfigureAwait(false);
    }

    private static async Task InstallAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StoreVersion expected, CancellationToken cancellationToken)
    {
        foreach (var script in OrleansStoreScripts.InOrder())
        {
            await ExecuteAsync(connection, transaction, script, cancellationToken).ConfigureAwait(false);
        }

        await ExecuteAsync(
            connection,
            transaction,
            $"CREATE TABLE IF NOT EXISTS {VersionTable} (version text NOT NULL); DELETE FROM {VersionTable};",
            cancellationToken).ConfigureAwait(false);
        await using var insert = new NpgsqlCommand($"INSERT INTO {VersionTable} (version) VALUES (@version)", connection, transaction);
        insert.Parameters.AddWithValue("version", expected.Value);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<StoreVersion?> ReadVersionAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var tableExists = await ScalarAsync(connection, transaction, $"SELECT to_regclass('{VersionTable}') IS NOT NULL", cancellationToken)
            .ConfigureAwait(false) is true;
        return tableExists
            && await ScalarAsync(connection, transaction, $"SELECT version FROM {VersionTable} LIMIT 1", cancellationToken)
                .ConfigureAwait(false) is string text
            ? new StoreVersion(text)
            : null;
    }

    private static async Task<object?> ScalarAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Orleans store: {Action} (found version {Found}, expected {Expected}).")]
    private static partial void LogDecision(ILogger logger, OrleansStoreAction action, string found, string expected);
}
