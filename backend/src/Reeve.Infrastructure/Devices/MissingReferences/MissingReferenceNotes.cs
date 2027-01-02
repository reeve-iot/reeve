using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal static class MissingReferenceNotes
{
    public const string AutomationKind = "automation.references_missing";
    public const string SceneKind = "scene.references_missing";
    public const string DashboardKind = "dashboard.references_missing";

    private const int NamedCalledWorkflows = 3;

    public static async Task NoteAsync(ReeveDbContext db, WorkflowDbContext? workflowDb, IBusinessEvents events, HomeObjectKind kind,
        IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var wanted = await DeriveAsync(db, workflowDb, kind, ids, now, cancellationToken).ConfigureAwait(false);
        var fingerprints = ids.ToDictionary(id => id, id => FingerprintOf(kind, id).Hash);
        var hashes = fingerprints.Values.ToArray();
        var open = await db.AlertRows.AsNoTracking().Where(row => row.Active && hashes.Contains(row.Fingerprint))
            .ToDictionaryAsync(row => row.Fingerprint, cancellationToken).ConfigureAwait(false);
        var differing = ids.Where(id => Differs(wanted.GetValueOrDefault(id), open.GetValueOrDefault(fingerprints[id]))).ToArray();
        if (differing.Length == 0) return;

        events.Raise(db, new MissingReferencesChanged(kind, differing));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public static AlertFingerprint FingerprintOf(HomeObjectKind kind, Guid id)
    {
        var (code, parameter) = kind switch
        {
            HomeObjectKind.Automation => (AutomationKind, "automationId"),
            HomeObjectKind.Scene => (SceneKind, "sceneId"),
            HomeObjectKind.Dashboard => (DashboardKind, "dashboardId"),
            HomeObjectKind.Helper => (HelperReferenceAlerts.Kind, "helperId"),
            _ => throw new InvalidOperationException($"No alert is raised about the references of a {kind}."),
        };
        return AlertFingerprint.Create(AlertKindCatalog.All[code], new Dictionary<string, string?> { [parameter] = id.ToString("D") });
    }

    public static Task<Dictionary<Guid, AlertRaiseRequest>> DeriveAsync(ReeveDbContext db, WorkflowDbContext? workflowDb,
        HomeObjectKind kind, IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken cancellationToken) =>
        kind switch
        {
            HomeObjectKind.Automation => AutomationsAsync(db,
                workflowDb ?? throw new InvalidOperationException("The references of automations are read with their workflows."),
                ids, now, cancellationToken),
            HomeObjectKind.Scene => ScenesAsync(db, ids, now, cancellationToken),
            HomeObjectKind.Dashboard => DashboardsAsync(db, ids, now, cancellationToken),
            HomeObjectKind.Helper => HelperReferenceAlerts.DeriveAsync(db, ids, now, cancellationToken),
            _ => throw new InvalidOperationException($"No alert is raised about the references of a {kind}."),
        };

    private static bool Differs(AlertRaiseRequest? wanted, AlertRow? open) =>
        wanted is null ? open is not null : !EfAlertRegistry.IsUnchanged(open?.ToRecord(), wanted);

    private static async Task<Dictionary<Guid, AlertRaiseRequest>> ScenesAsync(ReeveDbContext db, IReadOnlyCollection<Guid> ids,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var broken = await db.Scenes.AsNoTracking().Where(scene => ids.Contains(scene.Id))
            .Select(scene => new { scene.Id, scene.Name, Count = scene.DeviceActions.Count(action => !db.LogicalDevices.Any(device => device.Id == action.LogicalDeviceId)) })
            .Where(scene => scene.Count > 0)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return broken.ToDictionary(scene => scene.Id, scene => Request(HomeObjectKind.Scene, scene.Id, scene.Name, scene.Count, "", now));
    }

    private static async Task<Dictionary<Guid, AlertRaiseRequest>> AutomationsAsync(ReeveDbContext db, WorkflowDbContext workflowDb,
        IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stopped = db.Automations.Where(RemovedDeviceStop.Rule);
        var automations = await db.Automations.AsNoTracking().Include(automation => automation.Triggers).AsSingleQuery()
            .Where(automation => ids.Contains(automation.Id) && !stopped.Any(candidate => candidate.Id == automation.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var misses = await MissingReferenceReader.ForAutomationsAsync(db, workflowDb, automations, cancellationToken).ConfigureAwait(false);
        return automations.Where(automation => misses.Contains(automation.Id)).ToDictionary(automation => automation.Id,
            automation => Request(HomeObjectKind.Automation, automation.Id, automation.Name,
                misses[automation.Id].Select(item => item.Place).Distinct().Count(), CalledNames(misses[automation.Id]), now));
    }

    private static async Task<Dictionary<Guid, AlertRaiseRequest>> DashboardsAsync(ReeveDbContext db, IReadOnlyCollection<Guid> ids,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var dashboards = await db.SharedDashboards.AsNoTracking().Where(dashboard => ids.Contains(dashboard.Id))
            .Select(dashboard => new { dashboard.Id, dashboard.Name, dashboard.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var misses = await MissingReferenceReader.ForDashboardsAsync(db,
            dashboards.Select(dashboard => (dashboard.Id, (string?)dashboard.DefinitionJson)), cancellationToken).ConfigureAwait(false);
        return dashboards.Where(dashboard => misses.Contains(dashboard.Id)).ToDictionary(dashboard => dashboard.Id,
            dashboard => Request(HomeObjectKind.Dashboard, dashboard.Id, dashboard.Name,
                misses[dashboard.Id].Select(item => item.Location).Distinct().Count(), "", now));
    }

    private static AlertRaiseRequest Request(HomeObjectKind kind, Guid id, string name, int count, string called, DateTimeOffset now)
    {
        var fingerprint = FingerprintOf(kind, id);
        var definition = AlertKindCatalog.All[fingerprint.Kind];
        var message = AlertMessages.Fill(definition.MessageTemplate,
            new Dictionary<string, string> { ["name"] = name, ["n"] = count.ToString(CultureInfo.InvariantCulture) });
        return new AlertRaiseRequest(fingerprint, definition.Severity!.Value,
            new AlertPayload(called.Length == 0 ? message : $"{message} Called workflows with such a place: {called}.", null, null,
                definition.DocumentationPath, JsonSerializer.Serialize(new { n = count, name, called })), now);
    }

    private static string CalledNames(IEnumerable<MissingReference> misses)
    {
        var names = misses.Where(miss => miss.CalledWorkflowName is not null)
            .DistinctBy(miss => miss.CalledWorkflowId)
            .Select(miss => $"'{miss.CalledWorkflowName}'")
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var listed = string.Join(", ", names.Take(NamedCalledWorkflows));
        return names.Count > NamedCalledWorkflows
            ? $"{listed} and {(names.Count - NamedCalledWorkflows).ToString(CultureInfo.InvariantCulture)} more"
            : listed;
    }
}
