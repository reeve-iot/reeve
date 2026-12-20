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
    private const string VersionTable = $"{OrleansDatabaseOptions.SchemaName}.reeve_cluster_store";

    private static readonly AdvisoryLockKey InstallLock = AdvisoryLockKey.FromHashedText("reeve.cluster-store.install");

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
                $"The cluster store is at version '{found?.Value ?? "none"}' but this build needs '{expected.Value}'. "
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
            await RequireSearchPathAsync(connection, cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task RequireSearchPathAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var searchPath = await ScalarAsync(connection, null, "SELECT current_setting('search_path')", cancellationToken)
            .ConfigureAwait(false) as string;
        if (searchPath is null || !searchPath.StartsWith(OrleansDatabaseOptions.SchemaName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The connection to the cluster store has the search path '{searchPath}' and not '{OrleansDatabaseOptions.SchemaName}'. "
                + "A connection pooler between Reeve and PostgreSQL drops the startup parameter that sets it: connect to PostgreSQL "
                + "directly, or configure the pooler to pass search_path through.");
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
        await ExecuteAsync(connection, transaction, $"DROP SCHEMA IF EXISTS {OrleansDatabaseOptions.SchemaName} CASCADE", cancellationToken)
            .ConfigureAwait(false);
        await InstallAsync(connection, transaction, expected, cancellationToken).ConfigureAwait(false);
    }

    private static async Task InstallAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StoreVersion expected, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, transaction, expected, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureSchemaAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var exists = await ScalarAsync(
            connection, transaction, $"SELECT to_regnamespace('{OrleansDatabaseOptions.SchemaName}') IS NOT NULL", cancellationToken)
            .ConfigureAwait(false) is true;
        if (exists)
        {
            return;
        }

        try
        {
            await ExecuteAsync(connection, transaction, $"CREATE SCHEMA {OrleansDatabaseOptions.SchemaName}", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw new InvalidOperationException(
                $"The role of the cluster database cannot create the schema '{OrleansDatabaseOptions.SchemaName}'. "
                + "Grant it CREATE on the database (GRANT CREATE ON DATABASE <database> TO <role>).",
                ex);
        }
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
            $"CREATE TABLE {VersionTable} (version text NOT NULL)",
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
        Message = "Cluster store: {Action} (found version {Found}, expected {Expected}).")]
    private static partial void LogDecision(ILogger logger, string action, string found, string expected);
}
