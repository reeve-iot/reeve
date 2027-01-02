using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class DeviceModelRevalidator
{
    internal static DeviceModelFindingEvaluation EvaluateChange(DeviceModelScanInput input, IReadOnlyList<DeviceReference> references,
        ModelChangeCause cause) => cause switch
        {
            ModelChangeCause.Structural or ModelChangeCause.Settle =>
                EvaluateReferences(input, references, RevalidationMode.Structural, ScanScope.Complete),
            ModelChangeCause.Passthrough { ChangedKeys: null } =>
                EvaluateReferences(input, references, RevalidationMode.Passthrough, ScanScope.Complete),
            ModelChangeCause.Passthrough { ChangedKeys: { } keys } => EvaluateReferences(input, Affected(references, keys.ToHashSet(StringComparer.Ordinal)),
                RevalidationMode.Passthrough, ScanScope.References),
            _ => throw new InvalidOperationException($"The model change cause {cause.GetType().Name} has no evaluation rule."),
        };

    private static DeviceReference[] Affected(IEnumerable<DeviceReference> references, IReadOnlySet<string> changedKeys) =>
        references.Where(reference => IsAffectedBy(reference, changedKeys)).ToArray();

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
            if (Reeve.Application.Devices.Canonical.ChannelMemberKeys.TryParse(key, out var path, out _, out _))
                key = $"{path}.channels";
            if (changedKeys.Contains(key)) return true;
        }
        return reference.ButtonIndex.HasValue && changedKeys.Any(key => key.EndsWith(".channels", StringComparison.OrdinalIgnoreCase));
    }
}
