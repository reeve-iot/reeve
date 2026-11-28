using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public enum MissingReferenceKind { Device, Helper }

public sealed record MissingReference(Guid ObjectId, string Location, MissingReferenceKind Kind, Guid TargetId)
{
    public MissingReferenceResponse ToResponse() =>
        new(Location, Kind == MissingReferenceKind.Device ? "device" : "helper", TargetId);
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
        var workflowIds = automations.Select(automation => automation.WorkflowId).Distinct().ToArray();
        var current = await workflowDb.Workflows.AsNoTracking()
            .Where(workflow => workflowIds.Contains(workflow.Id) && workflow.CurrentVersionId != null)
            .Select(workflow => new { workflow.Id, VersionId = workflow.CurrentVersionId!.Value })
            .ToDictionaryAsync(item => item.Id, item => item.VersionId, cancellationToken);
        var scans = await VersionScansAsync(workflowDb, current, cancellationToken);

        var candidates = new List<MissingReference>();
        foreach (var automation in automations)
        {
            foreach (var trigger in automation.Triggers) candidates.AddRange(TriggerCandidates(automation.Id, trigger));

            var scan = current.TryGetValue(automation.WorkflowId, out var versionId) ? scans.GetValueOrDefault(versionId) : null;
            foreach (var (parameter, deviceId) in AutomationInputReferenceReader.BoundDeviceParameters(automation.InputParametersJson, scan?.InputParametersJson))
                candidates.Add(new(automation.Id, $"input:{parameter}", MissingReferenceKind.Device, deviceId));
            if (scan is null) continue;
            candidates.AddRange(scan.Blocks.Select(block => new MissingReference(automation.Id, $"workflow:{block.Reference}", block.Kind, block.TargetId)));
        }

        return await FilterMissingAsync(db, candidates, cancellationToken);
    }

    public static async Task<IReadOnlyList<MissingReference>> ForTriggerAsync(ReeveDbContext db, AutomationTrigger trigger,
        CancellationToken cancellationToken) =>
        (await FilterMissingAsync(db, TriggerCandidates(trigger.AutomationId, trigger).ToList(), cancellationToken))[trigger.AutomationId].ToList();

    private static IEnumerable<MissingReference> TriggerCandidates(Guid automationId, AutomationTrigger trigger)
    {
        if (TriggerDeviceReference.Read(trigger) is { } deviceId)
            yield return new(automationId, $"trigger:{trigger.Id}", MissingReferenceKind.Device, deviceId);
        if (ReadHelperId(trigger.ConfigurationJson) is { } helperId)
            yield return new(automationId, $"trigger:{trigger.Id}", MissingReferenceKind.Helper, helperId);
    }

    private sealed record VersionScan(string? InputParametersJson, IReadOnlyList<(string Reference, MissingReferenceKind Kind, Guid TargetId)> Blocks);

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
                .Concat(HelperBlockReferences.Read(version.DefinitionJson).Select(block => (block.Reference, MissingReferenceKind.Helper, block.HelperId)))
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
        return await FilterMissingAsync(db, candidates, cancellationToken);
    }

    public static async Task<IReadOnlySet<Guid>> MissingDevicesAsync(ReeveDbContext db, IEnumerable<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var ids = deviceIds.Distinct().ToArray();
        if (ids.Length == 0) return new HashSet<Guid>();
        var existing = await db.LogicalDevices.AsNoTracking().Where(device => ids.Contains(device.Id)).Select(device => device.Id)
            .ToListAsync(cancellationToken);
        return ids.Except(existing).ToHashSet();
    }

    private static async Task<IReadOnlySet<Guid>> MissingHelpersAsync(ReeveDbContext db, IEnumerable<Guid> helperIds, CancellationToken cancellationToken)
    {
        var ids = helperIds.Distinct().ToArray();
        if (ids.Length == 0) return new HashSet<Guid>();
        var existing = await db.Helpers.AsNoTracking().Where(helper => ids.Contains(helper.Id)).Select(helper => helper.Id)
            .ToListAsync(cancellationToken);
        return ids.Except(existing).ToHashSet();
    }

    private static async Task<ILookup<Guid, MissingReference>> FilterMissingAsync(ReeveDbContext db, List<MissingReference> candidates,
        CancellationToken cancellationToken)
    {
        var devices = await MissingDevicesAsync(db, candidates.Where(item => item.Kind == MissingReferenceKind.Device).Select(item => item.TargetId), cancellationToken);
        var helpers = await MissingHelpersAsync(db, candidates.Where(item => item.Kind == MissingReferenceKind.Helper).Select(item => item.TargetId), cancellationToken);
        return candidates
            .Where(item => item.Kind == MissingReferenceKind.Device ? devices.Contains(item.TargetId) : helpers.Contains(item.TargetId))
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
