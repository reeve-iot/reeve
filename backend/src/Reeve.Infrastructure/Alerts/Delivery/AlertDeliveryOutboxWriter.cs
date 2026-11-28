using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Delivery;

internal static class AlertDeliveryOutboxWriter
{
    public static async Task EnqueueAsync(ReeveDbContext db, AlertRow row, AlertRecord after,
        IssueSeverity severity, bool pluginAuthored, IReadOnlyList<Guid> selectedSinkIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(selectedSinkIds);

        var sinkIds = await AlertDeliverySinks.LockExistingAsync(db, selectedSinkIds, ct);
        if (sinkIds.Count == 0) return;

        var kind = AlertKindCatalog.All[after.Kind];
        string? instanceName = null;
        if (pluginAuthored && after.PluginInstanceId is { } owner)
        {
            instanceName = await db.PluginInstances.AsNoTracking().Where(x => x.Id == owner).Select(x => x.DisplayName)
                .FirstOrDefaultAsync(ct);
        }

        var text = AlertDeliveryText.Compose(kind, instanceName, after.Payload.Message);
        foreach (var sinkId in sinkIds)
        {
            db.AlertDeliveryOutbox.Add(new AlertDeliveryOutboxRow
            {
                AlertId = after.Id,
                Fingerprint = after.Fingerprint,
                Occurrence = after.Occurrence,
                Severity = severity,
                SinkInstanceId = sinkId,
                Title = text.Title,
                Message = text.Message,
                Level = severity.ToString().ToLowerInvariant(),
                State = "Pending",
            });
        }

        row.DeliveredOccurrence = after.Occurrence;
        row.DeliveredSeverity = severity;

        var sinks = sinkIds.ToArray();
        await db.AlertDeliveryOutbox
            .Where(item => item.AlertId == after.Id && item.Occurrence == after.Occurrence && item.Severity < severity
                && item.State == "Pending" && sinks.Contains(item.SinkInstanceId))
            .ExecuteUpdateAsync(set => set
                .SetProperty(item => item.State, "Superseded")
                .SetProperty(item => item.CompletedAtUtc, item => DateTimeOffset.UtcNow)
                .SetProperty(item => item.ClaimToken, (Guid?)null)
                .SetProperty(item => item.ClaimedUntilUtc, (DateTimeOffset?)null), ct);
    }
}
