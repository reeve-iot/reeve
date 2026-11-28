using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices;

public interface ISourceTargetedCommandDispatcher
{
    Task<DeviceCommandResponse> SendCanonicalCommandToSourceAsync(Guid userId, Guid deviceSourceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default, string? idempotencyKey = null);

    Task<DeviceCommandResponse> SendCanonicalCommandFromValuesToSourceAsync(Guid userId, Guid deviceSourceId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default, string? idempotencyKey = null);

    Task<DeviceCommandResponse> SetRawPropertiesOnSourceAsync(Guid userId, Guid deviceSourceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default, string? idempotencyKey = null);
}
