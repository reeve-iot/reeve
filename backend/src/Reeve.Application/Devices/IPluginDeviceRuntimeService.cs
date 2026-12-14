using Reeve.Contracts.Devices;

using DeviceAvailability = Reeve.Domain.Entities.DeviceAvailability;

namespace Reeve.Application.Devices;

public interface IPluginDeviceRuntimeService
{
    Task NotifyRehomedAsync(
        Guid oldDeviceId,
        Guid targetDeviceId,
        DeviceAvailability? oldPreviousAvailability = null,
        DeviceAvailability? targetPreviousAvailability = null,
        Action<Func<CancellationToken, Task>>? deferPush = null,
        CancellationToken cancellationToken = default);
    Task<PluginDeviceRuntimeResolution> SyncDiscoveredDeviceAsync(
        PluginDeviceRuntimeDiscoveryRequest request,
        IReadOnlyCollection<DeviceCapabilityDto> capabilities,
        SourceHealth health,
        Action<Func<CancellationToken, Task>>? deferPush = null,
        CancellationToken cancellationToken = default);

    Task<PluginDeviceRuntimeResolution?> FindByExternalIdAsync(
        Guid pluginInstanceId,
        string externalId,
        CancellationToken cancellationToken = default);

    Task RecordSourceHealthAsync(
        Guid logicalDeviceId,
        Guid sourceId,
        SourceHealth health,
        DateTimeOffset? timestamp = null,
        Action<Func<CancellationToken, Task>>? deferPush = null,
        CancellationToken cancellationToken = default);

    Task<int> ReassertSourceHealthAsync(
        Guid logicalDeviceId,
        Guid sourceId,
        SourceHealth health,
        CancellationToken cancellationToken = default);
}

public sealed record PluginDeviceRuntimeDiscoveryRequest(
    Guid PluginInstanceId,
    string ExternalId,
    string SourceUniqueKey,
    string DeviceType,
    string FriendlyName,
    string? FirmwareVersion)
{
    public bool FriendlyNameIsFallback { get; init; }

    public bool DescriptorFollows { get; init; }
}

public sealed record PluginDeviceRuntimeResolution(
    Guid LogicalDeviceId,
    Guid DeviceSourceId,
    string ExternalId,
    bool CreatedLogicalDevice,
    bool CreatedDeviceSource);
