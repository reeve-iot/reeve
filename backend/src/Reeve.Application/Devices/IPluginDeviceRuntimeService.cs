using Reeve.Contracts.Devices;

namespace Reeve.Application.Devices;

public interface IPluginDeviceRuntimeService
{
    Task NotifyRehomedAsync(
        Guid oldDeviceId,
        Guid targetDeviceId,
        CancellationToken cancellationToken = default,
        Action<Func<CancellationToken, Task>>? deferPush = null);
    Task<PluginDeviceRuntimeResolution> SyncDiscoveredDeviceAsync(
        PluginDeviceRuntimeDiscoveryRequest request,
        IReadOnlyCollection<DeviceCapabilityDto> capabilities,
        SourceHealth health,
        CancellationToken cancellationToken = default,
        Action<Func<CancellationToken, Task>>? deferPush = null);

    Task<PluginDeviceRuntimeResolution?> FindByExternalIdAsync(
        Guid pluginInstanceId,
        string externalId,
        CancellationToken cancellationToken = default);

    Task RecordSourceHealthAsync(
        Guid logicalDeviceId,
        Guid sourceId,
        SourceHealth health,
        DateTimeOffset? timestamp = null,
        CancellationToken cancellationToken = default,
        Action<Func<CancellationToken, Task>>? deferPush = null);

    Task<int> ReassertSourceHealthAsync(
        Guid logicalDeviceId,
        Guid sourceId,
        SourceHealth health,
        DateTimeOffset timestamp,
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
