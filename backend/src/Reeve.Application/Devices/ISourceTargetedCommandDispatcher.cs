using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices;

public interface ISourceTargetedCommandDispatcher
{
    Task<DeviceCommandResponse> SendCanonicalCommandToSourceAsync(Guid userId, Guid deviceSourceId, CanonicalDeviceCommandRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default);

    Task<DeviceCommandResponse> SendCanonicalCommandFromValuesToSourceAsync(Guid userId, Guid deviceSourceId, IReadOnlyDictionary<string, JsonElement> values, string? idempotencyKey = null, CancellationToken cancellationToken = default);

    Task<DeviceCommandResponse> SetRawPropertiesOnSourceAsync(Guid userId, Guid deviceSourceId, IReadOnlyDictionary<string, JsonElement> properties, string? idempotencyKey = null, CancellationToken cancellationToken = default);
}
