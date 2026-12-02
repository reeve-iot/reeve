using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolPushDeviceAccess(Guid instanceId, HostCalls calls) : IPushDeviceAccess
{
    public async Task<IReadOnlyList<PushDeviceInfo>> GetPushDevicesAsync(Guid userId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.PushList,
            new PushListRequest(instanceId, userId),
            PoolPluginJson.Default.PushListRequest,
            PoolPluginJson.Default.PushDeviceListResponse,
            ct).ConfigureAwait(false);
        return answer.Devices;
    }

    public Task DeletePushDeviceAsync(Guid deviceId, CancellationToken ct) =>
        calls.CallAsync(
            HostTargets.PushDelete,
            new PushDeleteRequest(instanceId, deviceId),
            PoolPluginJson.Default.PushDeleteRequest,
            PoolProtocolJson.Default.PoolEmpty,
            ct);
}
