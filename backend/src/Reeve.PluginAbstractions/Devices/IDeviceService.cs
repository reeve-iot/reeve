using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAbstractions.Devices;

public interface IDeviceService
{
    Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetTypedDevicesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<TypedDeviceDetailResponse> GetTypedDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetTypedDevicesBulkAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default);

    Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid userId, Guid deviceId, DeviceHistoryQuery query, CancellationToken cancellationToken = default);

    /// <summary>Validates a canonical command against the device's per-instance capability descriptor and
    /// the generated catalog, then dispatches to the active source's plugin via its typed overload. The plugin performs all vendor translation internally.</summary>
    Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default, string? idempotencyKey = null);

    /// <summary>Widget/catalog-inferred command path: infers each value's kind from the generated catalog
    /// and dispatches through the same validated path as SendCanonicalCommandAsync. The only device-command surface a custom widget may reach — the raw-property escape hatch is off-limits to widgets.</summary>
    Task<DeviceCommandResponse> SendCanonicalCommandFromValuesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default, string? idempotencyKey = null);

    /// <summary>The raw-property write path: forwards keys straight to the plugin with no canonical
    /// translation or coercion — the sanctioned escape hatch for unmapped vendor properties. Still enforces access and key validation, so arbitrary keys are rejected. Prefer SendCanonicalCommandAsync when catalog-mappable.</summary>
    Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default, string? idempotencyKey = null);
}
