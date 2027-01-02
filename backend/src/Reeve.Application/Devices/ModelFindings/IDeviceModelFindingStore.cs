using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelFindings;

public sealed record DeviceModelFindingProposal(DeviceReference Reference, string Code, FindingSeverity Severity, string Message,
    string? ChannelLabel = null);

public interface IDeviceModelFindingStore
{
    Task<DeviceModelReconcileResult> ReconcileDeviceAsync(Guid deviceId,
        Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
        Guid? modelEventId, DateTimeOffset now, HoldSettling settling, CancellationToken cancellationToken);
    Task<IReadOnlyList<HoldChange>> SettleObjectsAsync(IReadOnlyCollection<FindingObject> objects,
        Func<CancellationToken, Task<IReadOnlyList<DeviceReference>>> read, DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<HoldChange>> ReapplyBlockingAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed record DeviceModelReconcileResult(IReadOnlyList<HoldChange> Changes);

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
