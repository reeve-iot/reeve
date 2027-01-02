using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices;

public interface IDeviceService
{
    Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetTypedDevicesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<TypedDeviceDetailResponse> GetTypedDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetTypedDevicesBulkAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default);

    Task EnsureDeviceViewableAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);

    Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid userId, Guid deviceId, DeviceHistoryQuery query, CancellationToken cancellationToken = default);

    Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default);

    Task<DeviceCommandResponse> SendCanonicalCommandFromValuesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default);

    Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default);
}
