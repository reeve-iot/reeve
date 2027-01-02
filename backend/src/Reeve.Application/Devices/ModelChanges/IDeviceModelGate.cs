using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelChanges;

public interface IDeviceModelGate
{
    Task<DeviceModelGateResult> ApplyAsync(Guid sourceId, ModelChangeOrigin origin,
        CapabilityAvailabilityDescriptor incomingDescriptor, CancellationToken cancellationToken);
    Task<DeviceModelGateResult> ApplyRedescribeAsync(Guid sourceId, CapabilityAvailabilityDescriptor incomingDescriptor,
        Guid jobId, CancellationToken cancellationToken);
    Task<DeviceModelGateResult> ApplyCollapsingAsync(Guid sourceId, ModelChangeOrigin origin,
        CapabilityAvailabilityDescriptor incomingDescriptor, CollapseRequest collapse, Guid? redescribeJobId,
        CancellationToken cancellationToken);
    Task<DeviceModelCollapseResult?> ApplyDeferredCollapseAsync(Guid sourceId, CollapseRequest collapse, CancellationToken cancellationToken);
    Task LockForModelChangeAsync(IReadOnlyCollection<Guid> sourceIds, IReadOnlyCollection<Guid> deviceIds,
        CancellationToken cancellationToken);
    Task LockChannelLabelsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken);
    Task SettleChannelLabelsAsync(CancellationToken cancellationToken);
    Task<bool> RecordSourceAttachedInTransactionAsync(Guid deviceId, Guid sourceId, CancellationToken cancellationToken);
    Task RecordSourceRemovedInTransactionAsync(Guid deviceId, Guid sourceId, CancellationToken cancellationToken);
}

public sealed record DeviceModelGateResult(ModelChangePathKind Kind, Guid? EventId,
    CapabilityAvailabilityDescriptor Descriptor, IReadOnlySet<string> ChangedKeys)
{
    public bool DefinitionChanged { get; init; }
    public DeviceModelRehomeResult? Rehome { get; init; }
    public DeviceModelCollapseResult? Collapse { get; init; }
    public DeviceModelCollapseDeferred? CollapseDeferred { get; init; }
}

public sealed record CollapseRequest(Guid PluginInstanceId, string NewSourceExternalId,
    IReadOnlyList<CollapseReplacement> Replacements, IReadOnlyList<string> ReplacedSourceIds);

public sealed record DeviceModelCollapseResult(Guid NewDeviceId, Guid? EventId, IReadOnlyList<Guid> OldDeviceIds,
    IReadOnlyList<Guid> RetiredDeviceIds, IReadOnlyList<CollapseRemovedSource> RemovedSources, IReadOnlyList<string> Ignored)
{
    public IReadOnlyList<CollapseDevicePlan> Mapped { get; init; } = [];
    public IReadOnlyList<Guid> ExposureMovedFrom { get; init; } = [];
}

public sealed record DeviceModelCollapseDeferred(Guid ReportingDeviceId, IReadOnlyList<string> ReplacedSourceIds);

public sealed record CollapseRemovedSource(string ExternalId, Guid SourceId);

public sealed record DeviceModelRehomeResult(Guid OldDeviceId, Guid TargetDeviceId, bool TargetCreated, bool OldRetired)
{
    public DeviceAvailability? OldPreviousAvailability { get; init; }
    public DeviceAvailability? TargetPreviousAvailability { get; init; }
}
