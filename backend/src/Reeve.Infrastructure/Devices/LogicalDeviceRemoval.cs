using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Application.Devices;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices;

internal static class LogicalDeviceRemoval
{
    internal const int HistoryBatchSize = 5_000;

    internal const int OrphanDevicesPerPass = 20;

    private const string AggregateDevice = "\"logical_device_id\"";

    public static Task DeleteMergeSuggestionsAsync(ReeveDbContext dbContext, Guid logicalDeviceId, CancellationToken cancellationToken) =>
        dbContext.MergeSuggestions
            .Where(s => s.LeftLogicalDeviceId == logicalDeviceId || s.RightLogicalDeviceId == logicalDeviceId)
            .ExecuteDeleteAsync(cancellationToken);

    public static async Task<IReadOnlyList<string>> MetersReadingFromAsync(ReeveDbContext dbContext, IQueryable<Guid> deviceIds,
        CancellationToken cancellationToken) =>
        await dbContext.UtilityMeters.AsNoTracking()
            .Where(meter => deviceIds.Contains(meter.SourceDeviceId))
            .OrderBy(meter => meter.Name)
            .Select(meter => meter.Name)
            .ToListAsync(cancellationToken);

    public static bool IsMeterSourceRefusal(ReeveDbContext dbContext, Exception exception) =>
        exception is DbUpdateException
        {
            InnerException: Npgsql.PostgresException
            {
                SqlState: Npgsql.PostgresErrorCodes.ForeignKeyViolation or Npgsql.PostgresErrorCodes.RestrictViolation,
                ConstraintName: { } constraint,
            },
        }
        && string.Equals(constraint, MeterSourceConstraint(dbContext), StringComparison.Ordinal);

    private static string? MeterSourceConstraint(ReeveDbContext dbContext) =>
        dbContext.Model.FindEntityType(typeof(UtilityMeter))!.GetForeignKeys()
            .Single(key => key.PrincipalEntityType.ClrType == typeof(LogicalDevice))
            .GetConstraintName();

    public static Task RemoveAsync(ReeveDbContext dbContext, LogicalDevice device, CancellationToken cancellationToken) =>
        RemoveAsync(dbContext, [device], cancellationToken);

    public static async Task RemoveAsync(ReeveDbContext dbContext, IReadOnlyCollection<LogicalDevice> devices, CancellationToken cancellationToken)
    {
        var ids = devices.Select(device => device.Id).ToList();
        await dbContext.Helpers.Where(helper => helper.AttachedToLogicalDeviceId != null && ids.Contains(helper.AttachedToLogicalDeviceId.Value))
            .LoadAsync(cancellationToken);
        dbContext.LogicalDevices.RemoveRange(devices);
    }

    public static async Task RemoveRowsAsync(ReeveDbContext dbContext, LogicalDevice device,
        CancellationToken cancellationToken)
    {
        var meters = await MetersReadingFromAsync(dbContext,
            dbContext.LogicalDevices.Where(item => item.Id == device.Id).Select(item => item.Id), cancellationToken);
        if (meters.Count > 0)
            throw new LogicalDeviceRemoveRejectedException(device.Id, MeterSourceRefusal.Explain("The device", "it", meters));
        await DeleteMergeSuggestionsAsync(dbContext, device.Id, cancellationToken);
        await RemoveAsync(dbContext, device, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await AutomationModelBlock.ReleaseUnblockedAsync(dbContext, cancellationToken);
    }

    public static async Task<long> DeleteHistoryAsync(
        ReeveDbContext dbContext, Guid logicalDeviceId, CancellationToken cancellationToken,
        int maxBatchesPerTable = int.MaxValue, int batchSize = HistoryBatchSize)
    {
        if (dbContext.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("History is deleted in bounded batches outside any transaction.");
        }

        long deleted = 0;
        foreach (var table in Tables(dbContext))
        {
            cancellationToken.ThrowIfCancellationRequested();
            deleted += await DeleteBatchesAsync(dbContext, table, logicalDeviceId, maxBatchesPerTable, batchSize, cancellationToken);
        }

        return deleted;
    }

    public static async Task<IReadOnlyList<Guid>> FindOrphansAsync(ReeveDbContext dbContext, CancellationToken cancellationToken)
    {
        var devices = dbContext.Model.FindEntityType(typeof(LogicalDevice))!;
        var devicesTable = Quote(devices.GetSchema(), devices.GetTableName()!);
        var deviceIdColumn = Quote(devices.FindProperty(nameof(LogicalDevice.Id))!.GetColumnName(StoreObjectIdentifier.Table(devices.GetTableName()!, devices.GetSchema()))!);

        var sources = Tables(dbContext).Select(t => (t.Name, t.Device)).ToList();
        if (await AggregateTableAsync(dbContext, cancellationToken) is { } aggregate)
        {
            sources.Add((aggregate, AggregateDevice));
        }

        var orphans = new HashSet<Guid>();
        foreach (var (name, device) in sources)
        {
            var sql = $"""
                WITH RECURSIVE ids AS (
                    (SELECT {device} AS id FROM {name} ORDER BY {device} LIMIT 1)
                    UNION ALL
                    SELECT (SELECT n.{device} FROM {name} n WHERE n.{device} > ids.id ORDER BY n.{device} LIMIT 1)
                    FROM ids WHERE ids.id IS NOT NULL)
                SELECT ids.id AS "Value" FROM ids
                WHERE ids.id IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM {devicesTable} d WHERE d.{deviceIdColumn} = ids.id)
                LIMIT {OrphanDevicesPerPass}
                """;
            orphans.UnionWith(await dbContext.Database.SqlQueryRaw<Guid>(sql).ToListAsync(cancellationToken));
        }

        return orphans.Take(OrphanDevicesPerPass).ToList();
    }

    public static async Task RunAtomicallyAsync(ReeveDbContext dbContext, Func<Task> action, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is not null)
        {
            await action();
            return;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await action();
        await transaction.CommitAsync(cancellationToken);
    }

    public static async Task RunAtomicallyAsync(ReeveDbContext dbContext, IChangeLog changeLog,
        Func<Task<IReadOnlyCollection<ChangeEntry>>> action, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is { } open)
        {
            ConfigWrite.Defer(open, await action());
            return;
        }

        await RunAtomicallyAsync(dbContext, async () =>
            await ConfigWrite.AppendBeforeCommitAsync(dbContext.Database.CurrentTransaction!, changeLog, await action(), cancellationToken),
            cancellationToken);
    }

    private static async Task<long> DeleteBatchesAsync(
        ReeveDbContext dbContext, HistoryTable table, Guid logicalDeviceId, int maxBatches, int batchSize, CancellationToken cancellationToken)
    {
        var sql = $$"""
            DELETE FROM {{table.Name}} AS h
            USING (SELECT {{table.Time}} AS t, {{table.Id}} AS i FROM {{table.Name}} WHERE {{table.Device}} = {0} LIMIT {1}) AS d
            WHERE h.{{table.Time}} = d.t AND h.{{table.Id}} = d.i
            """;

        long deleted = 0;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var count = await dbContext.Database.ExecuteSqlRawAsync(sql, [logicalDeviceId, batchSize], cancellationToken);
            deleted += count;
            if (count < batchSize) break;
        }

        return deleted;
    }

    public static async Task<long> DeleteAggregateRowsAsync(
        ReeveDbContext dbContext, Guid logicalDeviceId, CancellationToken cancellationToken,
        int maxBatches = int.MaxValue, int batchSize = HistoryBatchSize)
    {
        if (dbContext.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Aggregate rows are deleted outside any transaction.");
        }

        if (await AggregateTableAsync(dbContext, cancellationToken) is not { } aggregate)
        {
            return 0;
        }

        var sql = $$"""
            DELETE FROM {{aggregate}} AS h
            USING (SELECT "time_bucket" AS t, "MetricName" AS m FROM {{aggregate}} WHERE {{AggregateDevice}} = {0} LIMIT {1}) AS d
            WHERE h.{{AggregateDevice}} = {0} AND h."time_bucket" = d.t AND h."MetricName" = d.m
            """;

        long deleted = 0;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var count = await dbContext.Database.ExecuteSqlRawAsync(sql, [logicalDeviceId, batchSize], cancellationToken);
            deleted += count;
            if (count < batchSize) break;
        }

        return deleted;
    }

    private static async Task<string?> AggregateTableAsync(ReeveDbContext dbContext, CancellationToken cancellationToken)
    {
        var names = await dbContext.Database.SqlQueryRaw<string>(
            """
            SELECT format('%I.%I', materialization_hypertable_schema, materialization_hypertable_name) AS "Value"
            FROM timescaledb_information.continuous_aggregates
            WHERE view_schema = 'telemetry' AND view_name = 'device_telemetry_hourly'
            """).ToListAsync(cancellationToken);
        return names.SingleOrDefault();
    }

    private static IEnumerable<HistoryTable> Tables(ReeveDbContext dbContext)
    {
        yield return Describe(dbContext, typeof(TelemetrySample), nameof(TelemetrySample.RecordedAtUtc));
        yield return Describe(dbContext, typeof(DeviceStateEvent), nameof(DeviceStateEvent.OccurredAtUtc));
        yield return Describe(dbContext, typeof(DeviceEventLog), nameof(DeviceEventLog.OccurredAtUtc));
    }

    private static HistoryTable Describe(ReeveDbContext dbContext, Type entity, string timeProperty)
    {
        var type = dbContext.Model.FindEntityType(entity)!;
        var store = StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema());
        string Column(string property) => Quote(type.FindProperty(property)!.GetColumnName(store)!);
        return new HistoryTable(
            Quote(type.GetSchema(), type.GetTableName()!), Column(timeProperty), Column("Id"), Column("LogicalDeviceId"));
    }

    private static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    private static string Quote(string? schema, string table) => schema is null ? Quote(table) : $"{Quote(schema)}.{Quote(table)}";

    private readonly record struct HistoryTable(string Name, string Time, string Id, string Device);
}
