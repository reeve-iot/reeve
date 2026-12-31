using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public enum MissingReferenceKind { Device, Helper, Scene, Workflow, Geofence }

public sealed record MissingReference(Guid ObjectId, string Location, MissingReferenceKind Kind, Guid TargetId,
    Guid? CalledWorkflowId = null, string? CalledWorkflowName = null)
{
    public (Guid? CalledWorkflowId, string Location) Place => (CalledWorkflowId, Location);

    public MissingReferenceResponse ToResponse() =>
        new(Location, Kind switch
        {
            MissingReferenceKind.Device => "device",
            MissingReferenceKind.Helper => "helper",
            MissingReferenceKind.Scene => "scene",
            MissingReferenceKind.Workflow => "workflow",
            _ => "geofence",
        }, TargetId)
        {
            CalledWorkflowId = CalledWorkflowId,
            CalledWorkflowName = CalledWorkflowName,
        };
}

internal static class MissingReferenceReader
{
    public static async Task<ILookup<Guid, MissingReference>> ForScenesAsync(ReeveDbContext db,
        IEnumerable<SceneDeviceAction> actions, CancellationToken cancellationToken)
    {
        var list = actions.ToList();
        var missing = await MissingDevicesAsync(db, list.Select(action => action.LogicalDeviceId), cancellationToken);
        return list.Where(action => missing.Contains(action.LogicalDeviceId))
            .Select(action => new MissingReference(action.SceneId, $"action:{action.Id}", MissingReferenceKind.Device, action.LogicalDeviceId))
            .ToLookup(reference => reference.ObjectId);
    }

    public static async Task<ILookup<Guid, MissingReference>> ForAutomationsAsync(ReeveDbContext db, WorkflowDbContext workflowDb,
        IReadOnlyCollection<Automation> automations, CancellationToken cancellationToken)
    {
        if (automations.Count == 0) return Array.Empty<MissingReference>().ToLookup(reference => reference.ObjectId);
        var candidates = await CandidatesAsync(workflowDb, automations, cancellationToken);
        var missingWorkflows = await MissingAsync(workflowDb.Workflows.Select(workflow => workflow.Id), TargetsOf(candidates, MissingReferenceKind.Workflow), cancellationToken);
        return await FilterMissingAsync(db, candidates, missingWorkflows, cancellationToken);
    }

    public static async Task<IReadOnlySet<Guid>> AutomationsNamingAsync(WorkflowDbContext workflowDb,
        IReadOnlyCollection<Automation> automations, MissingReferenceKind kind, Guid targetId, CancellationToken cancellationToken) =>
        (await CandidatesAsync(workflowDb, automations, cancellationToken))
        .Where(reference => reference.Kind == kind && reference.TargetId == targetId)
        .Select(reference => reference.ObjectId)
        .ToHashSet();

    public static async Task<IReadOnlyList<(Guid Id, string Name)>> WorkflowsNamingAsync(WorkflowDbContext workflowDb, Guid ownerId,
        MissingReferenceKind kind, Guid targetId, CancellationToken cancellationToken)
    {
        var owned = await workflowDb.Workflows.AsNoTracking()
            .Where(workflow => workflow.CreatedByUserId == ownerId && workflow.CurrentVersionId != null)
            .Select(workflow => workflow.Id)
            .ToListAsync(cancellationToken);
        var reached = await ReachAsync(workflowDb, owned, cancellationToken);
        return reached.Values
            .Where(chain => !(kind == MissingReferenceKind.Workflow && chain[0].Id == targetId)
                && chain.Any(workflow => workflow.Scan.Blocks.Any(block => block.Kind == kind && block.TargetId == targetId)))
            .Select(chain => (chain[0].Id, chain[0].Name))
            .ToList();
    }

    private static async Task<List<MissingReference>> CandidatesAsync(WorkflowDbContext workflowDb,
        IReadOnlyCollection<Automation> automations, CancellationToken cancellationToken)
    {
        var reached = await ReachAsync(workflowDb, automations.Select(automation => automation.WorkflowId).Distinct().ToArray(), cancellationToken);

        var candidates = new List<MissingReference>();
        foreach (var automation in automations)
        {
            foreach (var trigger in automation.Triggers) candidates.AddRange(TriggerCandidates(automation.Id, trigger));

            var chain = reached.GetValueOrDefault(automation.WorkflowId);
            var scan = chain?[0].Scan;
            foreach (var (parameter, deviceId) in AutomationInputReferenceReader.BoundDeviceParameters(automation.InputParametersJson, scan?.InputParametersJson))
                candidates.Add(new(automation.Id, $"input:{parameter}", MissingReferenceKind.Device, deviceId));
            foreach (var (parameter, sceneId) in AutomationInputReferenceReader.BoundSceneParameters(automation.InputParametersJson, scan?.InputParametersJson))
                candidates.Add(new(automation.Id, $"input:{parameter}", MissingReferenceKind.Scene, sceneId));
            if (chain is null) continue;
            candidates.AddRange(chain[0].Scan.Blocks.Select(block => new MissingReference(automation.Id, $"workflow:{block.Reference}", block.Kind, block.TargetId)));
            candidates.AddRange(chain.Skip(1).SelectMany(called => called.Scan.Blocks
                .Where(block => block.Kind != MissingReferenceKind.Device)
                .Select(block => new MissingReference(automation.Id, $"workflow:{block.Reference}", block.Kind, block.TargetId, called.Id, called.Name))));
        }

        return candidates;
    }

    private static async Task<Dictionary<Guid, IReadOnlyList<PublishedWorkflow>>> ReachAsync(WorkflowDbContext workflowDb,
        IReadOnlyCollection<Guid> rootIds, CancellationToken cancellationToken)
    {
        var roots = await PublishedAsync(workflowDb, rootIds, cancellationToken);
        if (!roots.Values.Any(root => root.Scan.Blocks.Any(block => block.Kind == MissingReferenceKind.Workflow)))
            return roots.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<PublishedWorkflow>)[pair.Value]);

        var closures = await WorkflowClosureLookup.LoadAsync(workflowDb, cancellationToken);
        var closureOf = roots.Keys.ToDictionary(id => id, closures.Of);
        var called = await PublishedAsync(workflowDb, closureOf.Values.SelectMany(ids => ids).Where(id => !roots.ContainsKey(id)).Distinct().ToArray(),
            cancellationToken);
        return roots.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<PublishedWorkflow>)closureOf[pair.Key]
            .Select(id => roots.GetValueOrDefault(id) ?? called.GetValueOrDefault(id))
            .OfType<PublishedWorkflow>()
            .Where(workflow => workflow.OwnerId == pair.Value.OwnerId)
            .ToList());
    }

    private static async Task<Dictionary<Guid, PublishedWorkflow>> PublishedAsync(WorkflowDbContext workflowDb,
        IReadOnlyCollection<Guid> workflowIds, CancellationToken cancellationToken)
    {
        if (workflowIds.Count == 0) return [];
        var rows = await workflowDb.Workflows.AsNoTracking()
            .Where(workflow => workflowIds.Contains(workflow.Id) && workflow.CurrentVersionId != null)
            .Select(workflow => new { workflow.Id, workflow.Name, workflow.CreatedByUserId, VersionId = workflow.CurrentVersionId!.Value })
            .ToListAsync(cancellationToken);
        var scans = await VersionScansAsync(workflowDb, rows.ToDictionary(row => row.Id, row => row.VersionId), cancellationToken);
        return rows.Where(row => scans.ContainsKey(row.VersionId))
            .ToDictionary(row => row.Id, row => new PublishedWorkflow(row.Id, row.Name, row.CreatedByUserId, scans[row.VersionId]));
    }

    public static async Task<IReadOnlyList<MissingReference>> ForTriggerAsync(ReeveDbContext db, AutomationTrigger trigger,
        CancellationToken cancellationToken) =>
        (await FilterMissingAsync(db, TriggerCandidates(trigger.AutomationId, trigger).ToList(), new HashSet<Guid>(), cancellationToken))[trigger.AutomationId].ToList();

    private static IEnumerable<MissingReference> TriggerCandidates(Guid automationId, AutomationTrigger trigger)
    {
        if (TriggerDeviceReference.Read(trigger) is { } deviceId)
            yield return new(automationId, $"trigger:{trigger.Id}", MissingReferenceKind.Device, deviceId);
        if (ReadHelperId(trigger.ConfigurationJson) is { } helperId)
            yield return new(automationId, $"trigger:{trigger.Id}", MissingReferenceKind.Helper, helperId);
        if (GeofenceTriggers.ZoneOf(trigger.TriggerTypeId, trigger.ConfigurationJson) is { } geofenceId)
            yield return new(automationId, $"trigger:{trigger.Id}", MissingReferenceKind.Geofence, geofenceId);
    }

    private sealed record VersionScan(string? InputParametersJson, IReadOnlyList<(string Reference, MissingReferenceKind Kind, Guid TargetId)> Blocks);

    private sealed record PublishedWorkflow(Guid Id, string Name, Guid OwnerId, VersionScan Scan);

    private static readonly ConcurrentDictionary<Guid, VersionScan> Scans = new();
    private const int ScanCacheLimit = 4096;

    private static async Task<Dictionary<Guid, VersionScan>> VersionScansAsync(WorkflowDbContext workflowDb, IReadOnlyDictionary<Guid, Guid> versionOfWorkflow,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, VersionScan>();
        var unseen = new List<Guid>();
        foreach (var versionId in versionOfWorkflow.Values.Distinct())
        {
            if (Scans.TryGetValue(versionId, out var cached)) result[versionId] = cached;
            else unseen.Add(versionId);
        }
        if (unseen.Count == 0) return result;

        var workflowOf = versionOfWorkflow.GroupBy(pair => pair.Value).ToDictionary(group => group.Key, group => group.First().Key);
        var versions = await workflowDb.WorkflowVersions.AsNoTracking().Where(version => unseen.Contains(version.Id))
            .Select(version => new { version.Id, version.InputParametersJson, version.DefinitionJson })
            .ToListAsync(cancellationToken);
        if (Scans.Count + versions.Count > ScanCacheLimit) Scans.Clear();
        foreach (var version in versions)
        {
            var blocks = WorkflowReferenceDefinitionReader.Read(workflowOf[version.Id], version.DefinitionJson)
                .Select(block => (block.Reference, MissingReferenceKind.Device, block.DeviceId))
                .Concat(BlockReferences.Read(version.DefinitionJson))
                .ToList();
            result[version.Id] = Scans[version.Id] = new VersionScan(version.InputParametersJson, blocks);
        }
        return result;
    }

    public static async Task<ILookup<Guid, MissingReference>> ForDashboardsAsync(ReeveDbContext db,
        IEnumerable<(Guid Id, string? DefinitionJson)> dashboards, CancellationToken cancellationToken)
    {
        var candidates = new List<MissingReference>();
        foreach (var (id, json) in dashboards)
        {
            var (devices, helpers) = DashboardDefinitionDeviceReferenceReader.ReadAll(json);
            candidates.AddRange(devices.Select(reference => new MissingReference(id, $"widget:{reference.Path}", MissingReferenceKind.Device, reference.DeviceId)));
            candidates.AddRange(helpers.Select(reference => new MissingReference(id, $"widget:{reference.Path}", MissingReferenceKind.Helper, reference.HelperId)));
        }
        return await FilterMissingAsync(db, candidates, new HashSet<Guid>(), cancellationToken);
    }

    public static Task<IReadOnlySet<Guid>> MissingDevicesAsync(ReeveDbContext db, IEnumerable<Guid> deviceIds, CancellationToken cancellationToken) =>
        MissingAsync(db.LogicalDevices.Select(device => device.Id), deviceIds, cancellationToken);

    private static async Task<IReadOnlySet<Guid>> MissingAsync(IQueryable<Guid> existing, IEnumerable<Guid> named, CancellationToken cancellationToken)
    {
        var ids = named.Distinct().ToArray();
        if (ids.Length == 0) return new HashSet<Guid>();
        return ids.Except(await existing.Where(id => ids.Contains(id)).ToListAsync(cancellationToken)).ToHashSet();
    }

    private static IEnumerable<Guid> TargetsOf(IEnumerable<MissingReference> candidates, MissingReferenceKind kind) =>
        candidates.Where(item => item.Kind == kind).Select(item => item.TargetId);

    private static async Task<ILookup<Guid, MissingReference>> FilterMissingAsync(ReeveDbContext db, List<MissingReference> candidates,
        IReadOnlySet<Guid> missingWorkflows, CancellationToken cancellationToken)
    {
        var missing = new Dictionary<MissingReferenceKind, IReadOnlySet<Guid>>
        {
            [MissingReferenceKind.Device] = await MissingDevicesAsync(db, TargetsOf(candidates, MissingReferenceKind.Device), cancellationToken),
            [MissingReferenceKind.Helper] = await MissingAsync(db.Helpers.Select(helper => helper.Id), TargetsOf(candidates, MissingReferenceKind.Helper), cancellationToken),
            [MissingReferenceKind.Scene] = await MissingAsync(db.Scenes.Select(scene => scene.Id), TargetsOf(candidates, MissingReferenceKind.Scene), cancellationToken),
            [MissingReferenceKind.Geofence] = await MissingAsync(db.Geofences.Select(geofence => geofence.Id), TargetsOf(candidates, MissingReferenceKind.Geofence), cancellationToken),
            [MissingReferenceKind.Workflow] = missingWorkflows,
        };
        return candidates
            .Where(item => missing[item.Kind].Contains(item.TargetId))
            .Distinct()
            .ToLookup(item => item.ObjectId);
    }

    internal static Guid? ReadHelperId(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(configurationJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("helperId", out var element)
                   && element.ValueKind == JsonValueKind.String
                   && Guid.TryParse(StoredJsonString.Read(element), out var helperId) && helperId != Guid.Empty
                ? helperId
                : null;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }
}
