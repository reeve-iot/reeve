using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelFindings;

public sealed record DeviceModelFindingProposal(DeviceReference Reference, string Code, FindingSeverity Severity, string Message,
    string? ChannelLabel = null);

public interface IDeviceModelFindingStore
{
    Task<DeviceModelReconcileResult> ReconcileDeviceAsync(Guid deviceId,
        Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
        Guid? modelEventId, DateTimeOffset now, CancellationToken cancellationToken, ModelScanKind scan = ModelScanKind.Other);
    Task<IReadOnlyList<Guid>> ReadDeviceIdsForObjectAsync(string objectType, Guid objectId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DisabledAutomation>> ReapplyBlockingAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<DeviceAlertSummary?> ReadDeviceAlertSummaryAsync(Guid deviceId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> ReadAlertReconciliationDeviceIdsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken cancellationToken);
}

public sealed record DeviceModelReconcileResult(IReadOnlyList<(string ObjectType, Guid ObjectId)> Affected, IReadOnlyList<DisabledAutomation> Disabled,
    IReadOnlyList<ResumedAutomation> Resumed);

public sealed record DisabledAutomation(Guid Id, string Name, string? Detail = null);

public sealed record ResumedAutomation(Guid Id, string Name, DateTimeOffset ResumedAtUtc);

public sealed record DeviceAlertFinding(string ObjectType, Guid ObjectId, string Code);

public sealed record DeviceAlertSummary(string DeviceName, bool IsRetired, string? ReplacementName,
    int OpenErrorObjectCount, IReadOnlyList<DeviceAlertFinding> Findings);

public sealed record DeviceModelScanInput(
    IReadOnlyList<DeviceSourceModel> Sources,
    IReadOnlyDictionary<ChannelRenumberKey, int?> Renumbered,
    DeviceRetirement? Retired,
    bool ButtonListDropped = false,
    IReadOnlySet<DeviceModelReferenceKey>? OpenChannelMissing = null,
    string? DeviceName = null,
    IReadOnlyDictionary<ChannelRenumberKey, string>? PriorChannelLabels = null,
    IReadOnlyDictionary<DeviceModelReferenceKey, string>? OpenFindingLabels = null,
    IReadOnlyDictionary<ChannelRenumberKey, string>? OperatorChannelLabels = null)
{
    public IEnumerable<Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor?> Descriptors =>
        Sources.Select(source => source.Descriptor);
}

public sealed record DeviceRetirement(bool ReplacementExists);
