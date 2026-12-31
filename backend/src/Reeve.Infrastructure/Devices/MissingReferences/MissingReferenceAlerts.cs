using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public sealed class MissingReferenceAlerts(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    ISystemClock clock,
    ILogger<MissingReferenceAlerts> logger)
{
    public const string AutomationKind = "automation.references_missing";
    public const string SceneKind = "scene.references_missing";
    public const string DashboardKind = "dashboard.references_missing";
    private static readonly string[] Kinds = [AutomationKind, SceneKind, DashboardKind];

    private sealed record Desired(AlertFingerprint Fingerprint, string Message, int Count, string Name);

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var desired = await DeriveAsync(cancellationToken).ConfigureAwait(false);
        var open = (await openAlerts.ListOpenAsync(Kinds, cancellationToken).ConfigureAwait(false))
            .ToDictionary(item => item.Fingerprint, StringComparer.Ordinal);
        var now = clock.UtcNow;
        var failures = new List<Exception>();

        foreach (var alert in desired.Values)
        {
            if (open.TryGetValue(alert.Fingerprint.Hash, out var existing) && Read(existing.MetadataJson) == (alert.Count, alert.Name)) continue;
            try
            {
                var kind = AlertKindCatalog.All[alert.Fingerprint.Kind];
                await alerts.RaiseAsync(new AlertRaiseRequest(alert.Fingerprint, kind.Severity!.Value,
                    new AlertPayload(alert.Message, null, null, kind.DocumentationPath, JsonSerializer.Serialize(new { n = alert.Count, name = alert.Name })), now),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not raised.", alert.Fingerprint.Kind, alert.Fingerprint.Hash);
                failures.Add(exception);
            }
        }

        foreach (var stale in open.Values.Where(item => !desired.ContainsKey(item.Fingerprint)))
        {
            try { await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not cleared.", stale.Kind, stale.Fingerprint);
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException($"{failures.Count} alerts about missing references were not written.", failures);
        }
    }

    private async Task<Dictionary<string, Desired>> DeriveAsync(CancellationToken cancellationToken)
    {
        var desired = new Dictionary<string, Desired>(StringComparer.Ordinal);
        void Add(string code, string parameter, Guid id, string name, int count)
        {
            var kind = AlertKindCatalog.All[code];
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { [parameter] = id.ToString("D") });
            var message = AlertMessages.Fill(kind.MessageTemplate,
                new Dictionary<string, string> { ["name"] = name, ["n"] = count.ToString(CultureInfo.InvariantCulture) });
            desired[fingerprint.Hash] = new Desired(fingerprint, message, count, name);
        }

        var brokenScenes = await db.Scenes.AsNoTracking()
            .Select(scene => new { scene.Id, scene.Name, Count = scene.DeviceActions.Count(action => !db.LogicalDevices.Any(device => device.Id == action.LogicalDeviceId)) })
            .Where(scene => scene.Count > 0)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var scene in brokenScenes)
            Add(SceneKind, "sceneId", scene.Id, scene.Name, scene.Count);

        var stopped = db.Automations.Where(RemovedDeviceStop.Rule);
        var automations = await db.Automations.AsNoTracking().Include(automation => automation.Triggers)
            .Where(automation => !stopped.Any(candidate => candidate.Id == automation.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var automationMisses = await MissingReferenceReader.ForAutomationsAsync(db, workflowDb, automations, cancellationToken).ConfigureAwait(false);
        foreach (var automation in automations.Where(automation => automationMisses.Contains(automation.Id)))
            Add(AutomationKind, "automationId", automation.Id, automation.Name, automationMisses[automation.Id].Select(item => item.Location).Distinct().Count());

        var dashboards = await db.SharedDashboards.AsNoTracking().Select(dashboard => new { dashboard.Id, dashboard.Name, dashboard.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var dashboardMisses = await MissingReferenceReader.ForDashboardsAsync(db,
            dashboards.Select(dashboard => (dashboard.Id, (string?)dashboard.DefinitionJson)), cancellationToken).ConfigureAwait(false);
        foreach (var dashboard in dashboards.Where(dashboard => dashboardMisses.Contains(dashboard.Id)))
            Add(DashboardKind, "dashboardId", dashboard.Id, dashboard.Name, dashboardMisses[dashboard.Id].Select(item => item.Location).Distinct().Count());

        return desired;
    }

    private static (int?, string?) Read(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return (null, null);
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            int? count = document.RootElement.TryGetProperty("n", out var n) && n.TryGetInt32(out var value) ? value : null;
            var name = document.RootElement.TryGetProperty("name", out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;
            return (count, name);
        }
        catch (JsonException) { return (null, null); }
    }
}
