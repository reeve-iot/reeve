using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Alerts.Delivery;

public static class AlertDeliverySinks
{
    private const string SinkInstanceIdsProperty = "sinkInstanceIds";

    internal static async Task<IReadOnlyList<Guid>> LockExistingAsync(ReeveDbContext db, IReadOnlyCollection<Guid> ids,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];
        var wanted = ids.ToArray();
        return await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM integration.plugin_instances WHERE "Id" = ANY({wanted}) FOR KEY SHARE
            """).ToListAsync(ct).ConfigureAwait(false);
    }

    public static async Task<IReadOnlySet<Guid>> ExistingAsync(ReeveDbContext db, IReadOnlyCollection<Guid> ids,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return new HashSet<Guid>();
        var wanted = ids.ToList();
        return (await db.PluginInstances.AsNoTracking().Where(instance => wanted.Contains(instance.Id)).Select(instance => instance.Id)
            .ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
    }

    private static readonly string[] SinkInstanceIdsPath = new[] { SinkInstanceIdsProperty };

    internal static Task<int> ForgetAsync(ReeveDbContext db, Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var id = instanceId.ToString("D");
        return db.RuntimeSettings
            .Where(row => row.Category == AlertDeliverySettings.Category && row.Key == AlertDeliverySettings.Key
                && PostgresJsonFunctions.JsonbTypeof(PostgresJsonFunctions.JsonbObjectField(row.Value, SinkInstanceIdsProperty)) == "array"
                && PostgresJsonFunctions.JsonbContains(PostgresJsonFunctions.JsonbObjectField(row.Value, SinkInstanceIdsProperty), PostgresJsonFunctions.ToJsonb(id)))
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.Value, row => PostgresJsonFunctions.JsonbSet(row.Value, SinkInstanceIdsPath,
                    PostgresJsonFunctions.JsonbDelete(PostgresJsonFunctions.JsonbObjectField(row.Value, SinkInstanceIdsProperty), id)!))
                .SetProperty(row => row.UpdatedUtc, now), ct);
    }
}
