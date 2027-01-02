using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Reconciling;

internal sealed record StoredAlert(
    string Fingerprint, string Kind, bool Active, AlertState State, string ParametersJson, string? MetadataJson, string Message);

internal sealed record StoredAlerts(
    List<StoredAlert> Alerts, DateTimeOffset? NextSnoozeEndUtc, [property: JsonIgnore] long LoadStartedAt);

public static class AlertsConfigGroup
{
    public static IServiceCollection AddAlertsConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<StoredAlerts, OpenAlertState>(ConfigGroup.Alerts, Parts, (stored, _) => Build(stored));

    private static ConfigParts<ReeveDbContext, StoredAlerts> Parts { get; } = new(
        new StoredAlerts([], null, 0),
        new([typeof(AlertRow), typeof(PluginInstance)], ReadAlertsAsync),
        new(
            [typeof(AlertSuppressionRow)],
            async (db, rows, ct) => rows with { NextSnoozeEndUtc = await ReadNextSnoozeEndAsync(db, ct).ConfigureAwait(false) }));

    internal static Task<StoredAlerts> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        Parts.ReadAsync(db, null, null, cancellationToken);

    private static async Task<StoredAlerts> ReadAlertsAsync(ReeveDbContext db, StoredAlerts rows, CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var alerts = await db.AlertRows.AsNoTracking()
            .Where(row => row.Active || row.State == AlertState.Open)
            .OrderBy(row => row.Fingerprint)
            .Select(row => new StoredAlert(row.Fingerprint, row.Kind, row.Active, row.State, row.ParametersJson, row.MetadataJson, row.Message))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with { Alerts = alerts, LoadStartedAt = startedAt };
    }

    private static Task<DateTimeOffset?> ReadNextSnoozeEndAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.AlertSuppressions.AsNoTracking()
            .Where(row => row.Mode == AlertSuppressionMode.Snoozed)
            .MinAsync(row => row.UntilUtc, cancellationToken);

    internal static OpenAlertState Build(StoredAlerts stored) => new(
        stored.Alerts.Select(row => new OpenAlert(
            new OpenAlertRef(
                row.Fingerprint, row.Kind,
                JsonSerializer.Deserialize<Dictionary<string, string>>(row.ParametersJson) ?? [], row.MetadataJson, row.Message),
            row.Active, row.State)),
        stored.NextSnoozeEndUtc,
        stored.LoadStartedAt);
}
