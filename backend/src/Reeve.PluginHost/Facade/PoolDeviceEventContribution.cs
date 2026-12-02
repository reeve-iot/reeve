using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDeviceEventContribution(Guid instanceId, HostCalls calls) : IDeviceEventContribution
{
    public async Task<bool> ContributeEventAsync(Guid deviceId, DeviceEventOccurredEvent @event, DateTimeOffset? observedAtUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var answer = await calls.CallAsync(
            HostTargets.DevicesContributeEvent,
            new DevicesContributeEventRequest(instanceId, deviceId, @event, observedAtUtc),
            PoolPluginJson.Default.DevicesContributeEventRequest,
            PoolPluginJson.Default.ContributeEventResponse,
            ct).ConfigureAwait(false);
        return answer.Accepted;
    }
}
