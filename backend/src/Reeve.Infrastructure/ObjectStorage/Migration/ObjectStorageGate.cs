using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal interface IObjectStorageGate
{
    Task<ObjectStorageLease> EnterAsync(bool mutating, CancellationToken ct);

    IObjectStorageBackend CurrentBackendHint { get; }
}

internal sealed class ObjectStorageGateOptions
{
    public TimeSpan SharedWaitTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

internal sealed class ObjectStorageLease : IAsyncDisposable
{
    private static readonly AsyncLocal<int> AmbientLeaseDepth = new();
    private readonly IDbContextTransaction? _owned;
    private readonly DbContext? _ownedContext;
    private readonly bool _mutating;

    public ObjectStorageLease(IObjectStorageBackend backend, IDbContextTransaction? owned, DbContext? ownedContext, bool mutating)
    {
        Backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _owned = owned;
        _ownedContext = ownedContext;
        _mutating = mutating;
    }

    public IObjectStorageBackend Backend { get; }

    internal static bool IsAmbientLeaseHeld => AmbientLeaseDepth.Value > 0;

    internal static IDisposable EnterAmbientScope()
    {
        var previous = AmbientLeaseDepth.Value;
        AmbientLeaseDepth.Value = previous + 1;
        return new AmbientScope(previous);
    }

    private sealed class AmbientScope(int previous) : IDisposable
    {
        public void Dispose() => AmbientLeaseDepth.Value = previous;
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        if (_owned is not null && _mutating)
        {
            await _owned.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_owned is not null)
        {
            await _owned.DisposeAsync().ConfigureAwait(false);
        }

        if (_ownedContext is not null)
        {
            await _ownedContext.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal readonly record struct ObjectStorageDrainAttempt(bool Acquired, TimeSpan WaitBound);

internal sealed record ObjectStorageAuthorityState(string ActiveBackend, Guid? MigrationId, string? MigrationStatus)
{
    public bool IsMigrationActive =>
        MigrationStatus is not null && ObjectStorageMigrationStatus.IsNonTerminal(MigrationStatus);
}

internal static class ObjectStorageAuthority
{
    private static readonly ConditionalWeakTable<IDbContextTransaction, object> LeasedTransactions = new();
    internal const string GateLockName = "reeve.object_storage.gate";

    internal const string AdmissionLockName = "reeve.object_storage.admission";

    internal const string WriteAdmissionLockName = "reeve.object_storage.write_admission";

    internal const string WriteLockName = "reeve.object_storage.write";

    internal const string MigrationMutexName = "reeve.object_storage.migration";
    private const string AdmissionCommandFailureKey = "Reeve.ObjectStorage.AdmissionCommandFailed";

    internal static void MarkAdmissionCommandFailure(Exception exception) =>
        exception.Data[AdmissionCommandFailureKey] = true;

    internal static bool IsAdmissionCommandFailure(Exception exception) =>
        exception.Data.Contains(AdmissionCommandFailureKey);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private const string ProbeDeadHolder =
        "set_config('tcp_keepalives_idle', '15', true), set_config('tcp_keepalives_interval', '5', true), " +
        "set_config('tcp_keepalives_count', '3', true), set_config('tcp_user_timeout', '30000', true)";

    private const string StateSql =
        "SELECT (SELECT CASE WHEN jsonb_typeof(r.value) = 'string' THEN r.value #>> '{}' END " +
        "FROM core.runtime_settings r WHERE r.category = 'object_storage' AND r.key = 'active_backend'), " +
        "m.id, m.status FROM (SELECT 1) AS one LEFT JOIN LATERAL " +
        "(SELECT id, status FROM core.object_storage_migration ORDER BY sequence DESC LIMIT 1) m ON TRUE";

    public static async Task<ObjectStorageAuthorityState> ReadUnderSharedGateAsync(
        ReeveDbContext db, bool mutating, TimeSpan timeout, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        var transaction = db.Database.CurrentTransaction;
        var alreadyLeased = ObjectStorageLease.IsAmbientLeaseHeld ||
                            (transaction is not null && LeasedTransactions.TryGetValue(transaction, out _));
        while (true)
        {
            var admitted = await TryAdmitAsync(db, mutating, alreadyLeased, ct).ConfigureAwait(false);

            if (admitted)
            {
                if (transaction is not null)
                {
                    LeasedTransactions.GetValue(transaction, static _ => new object());
                }

                return await ReadAsync(db, ct).ConfigureAwait(false);
            }

            if (mutating)
            {
                var current = await ReadAsync(db, ct).ConfigureAwait(false);
                if (current.IsMigrationActive)
                {
                    throw ActiveMigrationRefusals.Create();
                }
            }

            if (waited.Elapsed >= timeout)
            {
                throw new ObjectStorageMigrationInProgressException(
                    "Object storage is switching backends and could not start this operation; retry shortly.");
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> TryAdmitAsync(ReeveDbContext db, bool mutating, bool alreadyLeased, CancellationToken ct)
    {
        try
        {
            await using var command = CreateCommand(db,
                $"WITH operation_admission AS MATERIALIZED (SELECT CASE WHEN {alreadyLeased} THEN true ELSE pg_try_advisory_lock_shared(hashtextextended('{AdmissionLockName}', 0)) END AS acquired), " +
                $"write_admission AS MATERIALIZED (SELECT CASE WHEN {mutating} AND operation_admission.acquired AND NOT {alreadyLeased} THEN pg_try_advisory_lock_shared(hashtextextended('{WriteAdmissionLockName}', 0)) WHEN {mutating} AND NOT {alreadyLeased} THEN false ELSE true END AS acquired FROM operation_admission), " +
                $"gate AS MATERIALIZED (SELECT CASE WHEN operation_admission.acquired AND write_admission.acquired THEN CASE WHEN pg_try_advisory_xact_lock_shared(hashtextextended('{GateLockName}', 0)) THEN CASE WHEN {mutating} THEN pg_try_advisory_xact_lock_shared(hashtextextended('{WriteLockName}', 0)) ELSE true END ELSE false END ELSE false END AS acquired FROM operation_admission CROSS JOIN write_admission), " +
                $"released AS MATERIALIZED (SELECT gate.acquired, CASE WHEN {mutating} AND NOT {alreadyLeased} AND write_admission.acquired THEN pg_advisory_unlock_shared(hashtextextended('{WriteAdmissionLockName}', 0)) ELSE true END AS write_unlocked, CASE WHEN NOT {alreadyLeased} AND operation_admission.acquired THEN pg_advisory_unlock_shared(hashtextextended('{AdmissionLockName}', 0)) ELSE true END AS operation_unlocked FROM gate CROSS JOIN operation_admission CROSS JOIN write_admission) " +
                $"SELECT released.acquired AND released.write_unlocked AND released.operation_unlocked, {ProbeDeadHolder} FROM released");
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            return reader.GetBoolean(0);
        }
        catch (Exception ex)
        {
            if (!alreadyLeased && db is ObjectStorageGateDbContext)
            {
                MarkAdmissionCommandFailure(ex);
            }

            throw;
        }
    }

    public static async Task<ObjectStorageAuthorityState> ReadAsync(ReeveDbContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = CreateCommand(db, StateSql);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await ReadStateRowAsync(reader, ct).ConfigureAwait(false);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    public static async Task<bool> TryDrainAsync(
        ReeveDbContext db,
        TimeSpan timeout,
        bool withMigrationMutex,
        CancellationToken ct,
        TimeSpan? admissionHoldTimeout = null) =>
        (await TryDrainDetailedAsync(db, timeout, withMigrationMutex, ct, admissionHoldTimeout).ConfigureAwait(false)).Acquired;

    internal static async Task<ObjectStorageDrainAttempt> TryDrainDetailedAsync(
        ReeveDbContext db,
        TimeSpan timeout,
        bool withMigrationMutex,
        CancellationToken ct,
        TimeSpan? admissionHoldTimeout = null)
    {
        var waited = Stopwatch.StartNew();

        if (withMigrationMutex && !await PollAsync(db,
                $"SELECT pg_try_advisory_xact_lock(hashtextextended('{MigrationMutexName}', 0)), {ProbeDeadHolder}",
                waited, timeout, ct).ConfigureAwait(false))
        {
            return new ObjectStorageDrainAttempt(false, timeout);
        }

        if (!withMigrationMutex)
        {
            if (!await PollAsync(db,
                    $"SELECT pg_try_advisory_xact_lock(hashtextextended('{AdmissionLockName}', 0)), {ProbeDeadHolder}",
                    waited, timeout, ct).ConfigureAwait(false))
            {
                return new ObjectStorageDrainAttempt(false, timeout);
            }

            var cutoverAdmissionHeld = Stopwatch.StartNew();
            var cutoverHoldLimit = TimeSpan.FromTicks(Math.Min(timeout.Ticks,
                (admissionHoldTimeout ?? TimeSpan.FromSeconds(5)).Ticks));
            var cutoverAcquired = await PollAsync(db,
                $"SELECT pg_try_advisory_xact_lock(hashtextextended('{GateLockName}', 0)), {ProbeDeadHolder}",
                cutoverAdmissionHeld, cutoverHoldLimit, ct).ConfigureAwait(false);
            return new ObjectStorageDrainAttempt(cutoverAcquired, cutoverHoldLimit);
        }

        if (!await PollAsync(db,
                $"SELECT pg_try_advisory_xact_lock(hashtextextended('{WriteAdmissionLockName}', 0)), {ProbeDeadHolder}",
                waited, timeout, ct).ConfigureAwait(false))
        {
            return new ObjectStorageDrainAttempt(false, timeout);
        }

        var writeAdmissionHeld = Stopwatch.StartNew();
        var writeHoldLimit = TimeSpan.FromTicks(Math.Min(timeout.Ticks,
            (admissionHoldTimeout ?? TimeSpan.FromSeconds(5)).Ticks));
        var writesDrained = await PollAsync(db,
            $"SELECT pg_try_advisory_xact_lock(hashtextextended('{WriteLockName}', 0)), {ProbeDeadHolder}",
            writeAdmissionHeld, writeHoldLimit, ct).ConfigureAwait(false);
        return new ObjectStorageDrainAttempt(writesDrained, writeHoldLimit);
    }

    public static async Task<bool> TryTakeMigrationMutexAsync(ReeveDbContext db, CancellationToken ct)
    {
        await using var command = CreateCommand(db,
            $"SELECT pg_try_advisory_xact_lock(hashtextextended('{MigrationMutexName}', 0)), {ProbeDeadHolder}");
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private static async Task<bool> PollAsync(
        ReeveDbContext db, string trySql, Stopwatch waited, TimeSpan timeout, CancellationToken ct)
    {
        while (true)
        {
            await using (var command = CreateCommand(db, trySql))
            {
                if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
                {
                    return true;
                }
            }

            if (waited.Elapsed >= timeout)
            {
                return false;
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private static DbCommand CreateCommand(ReeveDbContext db, string sql)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        return command;
    }

    private static async Task<ObjectStorageAuthorityState> ReadStateRowAsync(DbDataReader reader, CancellationToken ct)
    {
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var active = reader.IsDBNull(0) ? null : reader.GetString(0);
        Guid? id = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        var status = reader.IsDBNull(2) ? null : reader.GetString(2);
        return new ObjectStorageAuthorityState(
            string.IsNullOrEmpty(active) ? MigrationStatusCache.DefaultBackendName : active,
            id,
            status);
    }
}

internal interface IObjectStorageConnectionRecovery
{
    Task UnlockAdvisoryLocksAsync(DbContext context);
    void ClearPool(DbContext context);
}

internal sealed class PostgresObjectStorageConnectionRecovery : IObjectStorageConnectionRecovery
{
    public async Task UnlockAdvisoryLocksAsync(DbContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_advisory_unlock_all()";
        await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public void ClearPool(DbContext context)
    {
        if (context.Database.GetDbConnection() is NpgsqlConnection connection)
        {
            NpgsqlConnection.ClearPool(connection);
        }
    }
}

internal sealed class ObjectStorageGate : IObjectStorageGate
{
    private readonly ReeveDbContext _db;
    private readonly IDbContextFactory<ObjectStorageGateDbContext> _contexts;
    private readonly IObjectStorageBackendResolver _resolver;
    private readonly MigrationStatusCache _cache;
    private readonly BackendCapReader _capReader;
    private readonly TimeSpan _sharedWaitTimeout;
    private readonly IObjectStorageConnectionRecovery _connectionRecovery;

    public ObjectStorageGate(
        ReeveDbContext db,
        IDbContextFactory<ObjectStorageGateDbContext> contexts,
        IObjectStorageBackendResolver resolver,
        MigrationStatusCache cache,
        BackendCapReader capReader,
        IOptions<ObjectStorageGateOptions> options,
        IObjectStorageConnectionRecovery? connectionRecovery = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _capReader = capReader ?? throw new ArgumentNullException(nameof(capReader));
        _sharedWaitTimeout = (options ?? throw new ArgumentNullException(nameof(options))).Value.SharedWaitTimeout;
        _connectionRecovery = connectionRecovery ?? new PostgresObjectStorageConnectionRecovery();
    }

    public IObjectStorageBackend CurrentBackendHint => _resolver.Resolve();

    public async Task<ObjectStorageLease> EnterAsync(bool mutating, CancellationToken ct)
    {
        if (_db.Database.CurrentTransaction is not null)
        {
            var joined = await ObjectStorageAuthority.ReadUnderSharedGateAsync(_db, mutating, _sharedWaitTimeout, ct).ConfigureAwait(false);
            return new ObjectStorageLease(Resolve(joined, mutating, ownConnection: null), owned: null, ownedContext: null, mutating);
        }

        ObjectStorageGateDbContext? own = null;
        IDbContextTransaction? transaction = null;
        try
        {
            own = await _contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
            await own.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            transaction = await own.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var state = await ObjectStorageAuthority.ReadUnderSharedGateAsync(own, mutating, _sharedWaitTimeout, ct).ConfigureAwait(false);
            return new ObjectStorageLease(Resolve(state, mutating, own), transaction, own, mutating);
        }
        catch (Exception ex) when (IsPoolExhaustion(ex))
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            await RecoverSuspectConnectionAsync(own, ex).ConfigureAwait(false);
            if (own is not null)
            {
                await own.DisposeAsync().ConfigureAwait(false);
            }

            throw new ObjectStorageUnavailableException(
                "Object storage has no free connection right now; retry shortly.", ex);
        }
        catch (Exception ex)
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            await RecoverSuspectConnectionAsync(own, ex).ConfigureAwait(false);
            if (own is not null)
            {
                await own.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    internal async Task RecoverSuspectConnectionAsync(ReeveDbContext? context, Exception exception)
    {
        if (context is null || !ObjectStorageAuthority.IsAdmissionCommandFailure(exception))
        {
            return;
        }

        try
        {
            await _connectionRecovery.UnlockAdvisoryLocksAsync(context).ConfigureAwait(false);
        }
        catch
        {
            _connectionRecovery.ClearPool(context);
        }
    }

    private static bool IsPoolExhaustion(Exception exception) =>
        DatabaseContention.FindProviderException<NpgsqlException>(exception) is { InnerException: TimeoutException } npgsql &&
        npgsql.Message.Contains("pool", StringComparison.OrdinalIgnoreCase);

    private IObjectStorageBackend Resolve(ObjectStorageAuthorityState state, bool mutating, ReeveDbContext? ownConnection)
    {
        _cache.Observe(state, InvalidateBackendCaps);

        if (mutating && state.IsMigrationActive)
        {
            throw ActiveMigrationRefusals.Create();
        }

        var backend = _resolver.ResolveByName(state.ActiveBackend)
            ?? throw new InvalidOperationException(
                $"The active object-storage provider '{state.ActiveBackend}' has no definition.");

        return ownConnection is not null && backend is IDatabaseResidentObjectStorageBackend resident
            ? resident.BindTo(ownConnection)
            : backend;
    }

    private void InvalidateBackendCaps()
    {
        _capReader.Invalidate();
    }
}
