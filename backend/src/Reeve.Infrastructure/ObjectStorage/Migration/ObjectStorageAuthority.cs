using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal static class ObjectStorageAuthority
{
    private const string MigrationMutexName = "reeve.object_storage.migration";

    internal static readonly AdvisoryLockKey MigrationMutex = AdvisoryLockKey.FromHashedText(MigrationMutexName);

    private const string ProbeDeadHolder =
        "set_config('tcp_keepalives_idle', '15', true), set_config('tcp_keepalives_interval', '5', true), " +
        "set_config('tcp_keepalives_count', '3', true), set_config('tcp_user_timeout', '30000', true)";

    private const string StateSql =
        "SELECT (SELECT CASE WHEN jsonb_typeof(r.value) = 'string' THEN r.value #>> '{}' END " +
        "FROM core.runtime_settings r WHERE r.category = 'object_storage' AND r.key = 'active_backend'), " +
        "m.id, m.status FROM (SELECT 1) AS one LEFT JOIN LATERAL " +
        "(SELECT id, status FROM core.object_storage_migration ORDER BY sequence DESC LIMIT 1) m ON TRUE";

    public static async Task<ObjectStorageState> ReadAsync(ReeveDbContext db, CancellationToken ct)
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

    public static async Task<bool> TryTakeMigrationMutexAsync(ReeveDbContext db, CancellationToken ct)
    {
        await using var command = CreateCommand(db,
            $"SELECT pg_try_advisory_xact_lock(hashtextextended('{MigrationMutexName}', 0)), {ProbeDeadHolder}");
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private static DbCommand CreateCommand(ReeveDbContext db, string sql)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        return command;
    }

    private static async Task<ObjectStorageState> ReadStateRowAsync(DbDataReader reader, CancellationToken ct)
    {
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var active = reader.IsDBNull(0) ? null : reader.GetString(0);
        Guid? id = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        var status = reader.IsDBNull(2) ? null : reader.GetString(2);
        return new ObjectStorageState(
            string.IsNullOrEmpty(active) ? ObjectStorageStateCache.DefaultBackendName : active,
            id,
            status);
    }
}
