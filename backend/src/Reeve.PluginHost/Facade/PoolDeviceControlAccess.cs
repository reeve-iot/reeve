using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDeviceControlAccess(Guid instanceId, HostCalls calls) : IDeviceControlAccess
{
    public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CommandAsync(null, deviceId, request, ct);
    }

    public Task<DeviceCommandResponse> SendCanonicalCommandForUserAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CommandAsync(userId, deviceId, request, ct);
    }

    public async Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var answer = await calls.CallAsync(
            HostTargets.DevicesRawProperties,
            new DevicesRawPropertiesRequest(instanceId, deviceId, properties),
            PoolPluginJson.Default.DevicesRawPropertiesRequest,
            PoolPluginJson.Default.DeviceCommandAnswer,
            ct).ConfigureAwait(false);
        return ReadResponse(answer, HostTargets.DevicesRawProperties);
    }

    private async Task<DeviceCommandResponse> CommandAsync(Guid? userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.DevicesCommand,
            () => new DevicesCommandRequest(instanceId, userId, deviceId, PoolContractJson.ToElement(request)),
            PoolPluginJson.Default.DevicesCommandRequest,
            PoolPluginJson.Default.DeviceCommandAnswer,
            ct).ConfigureAwait(false);
        return ReadResponse(answer, HostTargets.DevicesCommand);
    }

    private static DeviceCommandResponse ReadResponse(DeviceCommandAnswer answer, string target)
    {
        try
        {
            return PoolContractJson.FromElement<DeviceCommandResponse>(answer.Response);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, target);
        }
    }
}
