using Reeve.Infrastructure.Alerts.Following;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Domain.Entities;
using Reeve.Application.Devices;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

internal static class LogicalDeviceRemoval
{
    internal const int HistoryBatchSize = 5_000;

    internal const int OrphanDevicesPerPass = 20;

    private const string AggregateDevice = "\"logical_device_id\"";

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

    public static Task RemoveAsync(ReeveDbContext dbContext, IBusinessEvents events, LogicalDevice device,
        CancellationToken cancellationToken) =>
        RemoveAsync(dbContext, events, [device], cancellationToken);

    public static async Task RemoveAsync(ReeveDbContext dbContext, IBusinessEvents events,
        IReadOnlyCollection<LogicalDevice> devices, CancellationToken cancellationToken)
    {
        if (devices.Count == 0)
        {
            return;
        }

        var ids = devices.Select(device => device.Id).ToList();
        await CollapseStuckAlerts.NoteSourcesAsync(dbContext, events,
            dbContext.DeviceSources.Where(source => ids.Contains(EF.Property<Guid>(source, "LogicalDeviceId"))), cancellationToken);
        var attached = await dbContext.Helpers
            .Where(helper => helper.AttachedToLogicalDeviceId != null && ids.Contains(helper.AttachedToLogicalDeviceId.Value))
            .ToListAsync(cancellationToken);
        dbContext.LogicalDevices.RemoveRange(devices);
        events.Raise(dbContext, new DeviceRemoved([.. devices.Select(device => new RemovedDevice(device.Id, device.FriendlyName))]));
        if (attached.Count > 0)
            events.Raise(dbContext, new ObjectRemoved(HomeObjectKind.Helper, [.. attached.Select(helper => helper.Id)]));
    }

    public static async Task RemoveRowsAsync(ReeveDbContext dbContext, IBusinessEvents events, LogicalDevice device,
        CancellationToken cancellationToken)
    {
        var meters = await MetersReadingFromAsync(dbContext,
            dbContext.LogicalDevices.Where(item => item.Id == device.Id).Select(item => item.Id), cancellationToken);
        if (meters.Count > 0)
            throw new LogicalDeviceRemoveRejectedException(device.Id, MeterSourceRefusal.Explain("The device", "it", meters));
        await RemoveAsync(dbContext, events, device, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public static async Task<long> DeleteHistoryAsync(
        ReeveDbContext dbContext, Guid logicalDeviceId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("History is deleted one table at a time, outside any transaction.");
        }

        long deleted = await dbContext.TelemetrySamples
            .Where(sample => sample.LogicalDeviceId == logicalDeviceId)
            .ExecuteDeleteAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        deleted += await dbContext.DeviceStateEvents
            .Where(stateEvent => stateEvent.LogicalDeviceId == logicalDeviceId)
            .ExecuteDeleteAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        deleted += await dbContext.DeviceEventLogs
            .Where(eventLog => eventLog.LogicalDeviceId == logicalDeviceId)
            .ExecuteDeleteAsync(cancellationToken);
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
        yield return Describe(dbContext, typeof(TelemetrySample));
        yield return Describe(dbContext, typeof(DeviceStateEvent));
        yield return Describe(dbContext, typeof(DeviceEventLog));
    }

    private static HistoryTable Describe(ReeveDbContext dbContext, Type entity)
    {
        var type = dbContext.Model.FindEntityType(entity)!;
        var store = StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema());
        return new HistoryTable(
            Quote(type.GetSchema(), type.GetTableName()!), Quote(type.FindProperty("LogicalDeviceId")!.GetColumnName(store)!));
    }

    private static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    private static string Quote(string? schema, string table) => schema is null ? Quote(table) : $"{Quote(schema)}.{Quote(table)}";

    private readonly record struct HistoryTable(string Name, string Device);
}
