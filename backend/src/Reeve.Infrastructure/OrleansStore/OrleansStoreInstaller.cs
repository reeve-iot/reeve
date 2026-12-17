using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Cluster.HostWindow;

namespace Reeve.Infrastructure.OrleansStore;

public sealed partial class OrleansStoreInstaller(
    IOptions<OrleansDatabaseOptions> options,
    IHostWindowCheck window,
    ILogger<OrleansStoreInstaller> logger)
{
    private const string VersionTable = "reeve_orleans_store";

    private const string ForeignObjects = $"""
        SELECT 'table ' || c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE @relations AND n.nspname = 'public' AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S') AND c.relname <> '{VersionTable}'
        UNION ALL
        SELECT 'schema ' || nspname FROM pg_namespace
        WHERE nspname NOT IN ('public', 'information_schema') AND nspname NOT LIKE 'pg\_%'
        UNION ALL
        SELECT 'extension ' || extname FROM pg_extension WHERE extname <> 'plpgsql'
        """;

    private static readonly AdvisoryLockKey InstallLock = AdvisoryLockKey.FromHashedText("reeve.orleans-store.install");

    public async Task CheckReachableAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<OrleansStoreAction> EnsureAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync(StoreVersion.Current, cancellationToken);

    public async Task<OrleansStoreAction> EnsureAsync(StoreVersion expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await transaction.AdvisoryXactLockAsync(InstallLock, cancellationToken: cancellationToken).ConfigureAwait(false);

        var found = await ReadVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var otherMembersLive = await window.OtherMembersLiveAsync(cancellationToken).ConfigureAwait(false);
        var action = OrleansStoreDecision.Decide(found, expected, otherMembersLive);
        await ApplyAsync(action, connection, transaction, expected, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        LogDecision(logger, action.GetType().Name, found?.Value ?? "none", expected.Value);
        return action;
    }

    public Task VerifyAsync(CancellationToken cancellationToken = default) =>
        VerifyAsync(StoreVersion.Current, cancellationToken);

    public async Task VerifyAsync(StoreVersion expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var found = await ReadVersionAsync(connection, null, cancellationToken).ConfigureAwait(false);
        if (OrleansStoreDecision.Decide(found, expected, otherMembersLive: false) is not OrleansStoreAction.Keep)
        {
            throw new InvalidOperationException(
                $"The Orleans store is at version '{found?.Value ?? "none"}' but this build needs '{expected.Value}'. "
                + "Run the migration job (--migrate-only) or start one replica with Database:Startup:RunMigrationsOnStartup "
                + "enabled so that it installs the store.");
        }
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
        OrleansStoreAction.Refuse refusal => throw new HostWindowRefusedException(refusal.Reason),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static async Task RecreateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StoreVersion expected, CancellationToken cancellationToken)
    {
        await RequireOnlyOrleansAsync(connection, transaction, includeRelations: false, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "DROP SCHEMA public CASCADE; CREATE SCHEMA public;", cancellationToken)
            .ConfigureAwait(false);
        await WriteAsync(connection, transaction, expected, cancellationToken).ConfigureAwait(false);
    }

    private static async Task InstallAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StoreVersion expected, CancellationToken cancellationToken)
    {
        await RequireOnlyOrleansAsync(connection, transaction, includeRelations: true, cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, transaction, expected, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteAsync(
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

    private static async Task RequireOnlyOrleansAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, bool includeRelations, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ForeignObjects, connection, transaction);
        command.Parameters.AddWithValue("relations", includeRelations);
        var foreign = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            foreign.Add(reader.GetString(0));
        }

        if (foreign.Count > 0)
        {
            throw new OrleansStoreForeignObjectsException(
                $"The Orleans database holds objects that are not Orleans' ({string.Join(", ", foreign.Take(5))}). "
                + "Reeve installs into, and drops and installs again, a database of its own that holds nothing else: "
                + "point ConnectionStrings:Orleans at a new, empty database (CREATE DATABASE … TEMPLATE template0), "
                + "never at a database that holds other data or extensions.");
        }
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
    private static partial void LogDecision(ILogger logger, string action, string found, string expected);
}
