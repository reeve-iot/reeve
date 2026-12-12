using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class DeviceModelRevalidator(
    IDeviceModelFindingStore store,
    IEnumerable<IDeviceReferenceSource> referenceSources,
    ISystemClock clock,
    IDeviceModelFindingDeltaNotifier deltaNotifier,
    ILogger<DeviceModelRevalidator> logger,
    IDeviceModelAlerts alerts) : IDeviceModelRevalidator
{
    private readonly IDeviceReferenceSource[] sources = referenceSources.ToArray();

    public async Task<IReadOnlyList<Guid>> ReadReferencedDeviceIdsAsync(string objectType, Guid objectId, CancellationToken cancellationToken)
    {
        var deviceIds = new HashSet<Guid>();
        foreach (var source in sources.Where(source => source.ObjectType == objectType))
            foreach (var reference in await source.ReadForObjectAsync(objectId, cancellationToken)) deviceIds.Add(reference.DeviceId);
        return deviceIds.ToArray();
    }

    public async Task RevalidateDeviceAsync(Guid deviceId, RevalidationMode mode, Guid? modelEventId,
        IReadOnlySet<string>? changedKeys, ModelScanKind scan, CancellationToken cancellationToken)
    {
        var result = await store.ReconcileDeviceAsync(deviceId,
            async (input, ct) =>
            {
                var references = new List<DeviceReference>();
                foreach (var source in sources) references.AddRange(await source.ReadForDeviceAsync(deviceId, ct));
                if (changedKeys is { Count: > 0 }) references = references.Where(reference => IsAffectedBy(reference, changedKeys)).ToList();
                else if (changedKeys is { Count: 0 }) references.Clear();
                return EvaluateReferences(input, references, mode, changedKeys is null ? ScanScope.Complete : ScanScope.References);
            }, modelEventId, clock.UtcNow, cancellationToken, scan);
        await deltaNotifier.NotifyDeviceModelFindingsChangedAsync(new DeviceModelFindingsChangedEvent(deviceId,
            result.Affected.Select(item => new DeviceModelFindingObject(item.ObjectType, item.ObjectId)).ToArray()), cancellationToken);
        await PublishAlertsAsync(deviceId, result, cancellationToken);
    }

    private async Task PublishAlertsAsync(Guid deviceId, DeviceModelReconcileResult result, CancellationToken cancellationToken)
    {
        await alerts.AutomationsDisabledAsync(result.Disabled, AutomationDisabledReasons.DeviceModel, null, cancellationToken);
        await alerts.AutomationsResumedAsync(result.Resumed, cancellationToken);
        await alerts.SyncDevicesAsync([deviceId], cancellationToken);
    }

    internal static DeviceModelFindingEvaluation EvaluateReferences(
        DeviceModelScanInput input, IReadOnlyList<DeviceReference> references, RevalidationMode mode, ScanScope scope)
    {
        var sources = input.Sources;
        var renumbered = input.Renumbered;
        var desired = new List<DeviceModelFindingProposal>();
        var evaluated = references.Select(reference => new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference)).ToHashSet();
        foreach (var reference in references)
        {
            if (input.Retired is { } retired)
            {
                AddRetiredFinding(desired, reference, input, retired);
                continue;
            }

            if (reference.ObjectType == "device")
            {
                AddOrphanedLabelFinding(desired, reference, input);
                continue;
            }

            var buttonListDropped = reference.Kind == DeviceReferenceKind.ButtonEvent
                && (input.ButtonListDropped || input.OpenChannelMissing?.Contains(
                    new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference)) == true);
            var candidate = DeviceTargetResolver.Resolve(sources, reference, mode, renumbered, buttonListDropped);
            if (candidate is null) continue;
            var message = ModelFindingMessages.Candidate(candidate.Code, reference, input);
            desired.Add(new(reference, candidate.Code, candidate.Severity, message, ModelFindingMessages.LabelFor(reference, input)));
        }
        return new DeviceModelFindingEvaluation(evaluated, desired, scope);
    }

    private static void AddRetiredFinding(List<DeviceModelFindingProposal> desired, DeviceReference reference, DeviceModelScanInput input,
        DeviceRetirement retired)
    {
        if (!RetiredDeviceReferences.Keeps(reference)) return;
        var replacementMessage = ModelFindingMessages.Replaced(input.DeviceName, retired.ReplacementExists);
        desired.Add(new(reference, "device.replaced", FindingSeverity.Error, replacementMessage));
    }

    private static void AddOrphanedLabelFinding(List<DeviceModelFindingProposal> desired, DeviceReference reference, DeviceModelScanInput input)
    {
        var exists = input.Descriptors.Any(descriptor => descriptor?.Capabilities.Any(capability =>
            string.Equals(capability.Key, reference.CapabilityKey, StringComparison.OrdinalIgnoreCase)
            && capability.Kind == Reeve.Contracts.Devices.Canonical.CapabilityKind.Channel
            && Reeve.Contracts.Devices.Canonical.DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability)
                ?.Contains(reference.ChannelNumber!.Value) == true) == true);
        if (!exists)
            desired.Add(new(reference, "device.channel.labels-orphaned", FindingSeverity.Warning,
                ModelFindingMessages.LabelOrphaned(reference, input), ModelFindingMessages.LabelFor(reference, input)));
    }

    private static bool IsAffectedBy(DeviceReference reference, IReadOnlySet<string> changedKeys)
    {
        if (changedKeys.Contains("*")) return true;
        if (reference.CapabilityKey is { } key)
        {
            if (Reeve.Contracts.Devices.Canonical.CanonicalPropertyKey.TryParse(key, out var path, out _, out _))
                key = $"{path}.channels";
            if (changedKeys.Contains(key)) return true;
        }
        return reference.ButtonIndex.HasValue && changedKeys.Any(key => key.EndsWith(".channels", StringComparison.OrdinalIgnoreCase));
    }

    public async Task RevalidateObjectAsync(string objectType, Guid objectId, IReadOnlyCollection<Guid> deviceIdsBeforeWrite, CancellationToken cancellationToken)
    {
        try
        {
            await RevalidateObjectCoreAsync(objectType, objectId, deviceIdsBeforeWrite, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Device model revalidation failed after saving {ObjectType} {ObjectId}; no automatic retry is scheduled, but a later object save or device model event can retry reconciliation.", objectType, objectId);
        }
    }

    public async Task RevalidateCallersOfWorkflowAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        foreach (var source in sources)
        {
            try
            {
                foreach (var objectId in await source.ReadCallersOfWorkflowAsync(workflowId, cancellationToken))
                    await RevalidateObjectAsync(source.ObjectType, objectId, [], cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Device model revalidation of the {ObjectType} callers of workflow {WorkflowId} failed; no automatic retry is scheduled, but a later save of a caller can retry reconciliation.", source.ObjectType, workflowId);
            }
        }
    }

    public async Task ReapplyBlockingAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        try
        {
            var disabled = await store.ReapplyBlockingAsync(workflowId, clock.UtcNow, cancellationToken);
            await alerts.AutomationsDisabledAsync(disabled, AutomationDisabledReasons.DeviceModel, null, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Re-applying the blocking predicate after workflow {WorkflowId} changed failed; a later scan of a device it uses can retry.", workflowId);
        }
    }

    private async Task RevalidateObjectCoreAsync(string objectType, Guid objectId, IReadOnlyCollection<Guid> deviceIdsBeforeWrite, CancellationToken cancellationToken)
    {
        var sourcesForObject = sources.Where(source => source.ObjectType == objectType).ToArray();
        var references = new List<DeviceReference>();
        foreach (var source in sourcesForObject) references.AddRange(await source.ReadForObjectAsync(objectId, cancellationToken));
        var deviceIds = references.Select(reference => reference.DeviceId).Concat(deviceIdsBeforeWrite)
            .Concat(await store.ReadDeviceIdsForObjectAsync(objectType, objectId, cancellationToken)).Distinct().Order();
        foreach (var deviceId in deviceIds)
        {
            var result = await store.ReconcileDeviceAsync(deviceId, async (input, ct) =>
            {
                var current = new List<DeviceReference>();
                foreach (var source in sourcesForObject) current.AddRange(await source.ReadForObjectAsync(objectId, ct));
                current = current.Where(reference => reference.DeviceId == deviceId).ToList();
                return EvaluateReferences(input, current, RevalidationMode.Structural, ScanScope.ReferencesAndOpenFindings)
                    with { ObjectType = objectType, ObjectId = objectId, KeepExistingSeverity = true };
            }, null, clock.UtcNow, cancellationToken);
            await deltaNotifier.NotifyDeviceModelFindingsChangedAsync(new DeviceModelFindingsChangedEvent(deviceId,
                result.Affected.Select(item => new DeviceModelFindingObject(item.ObjectType, item.ObjectId)).ToArray()), cancellationToken);
            await PublishAlertsAsync(deviceId, result, cancellationToken);
        }
    }

}
