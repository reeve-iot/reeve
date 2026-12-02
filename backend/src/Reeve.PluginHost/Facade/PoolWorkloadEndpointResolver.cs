using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolWorkloadEndpointResolver(Guid instanceId, HostCalls calls) : IWorkloadEndpointResolver
{
    public async Task<string?> TryResolveWorkloadHostAsync(string workloadId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workloadId);
        var answer = await calls.CallAsync(
            HostTargets.WorkloadsEndpoint,
            new WorkloadsEndpointRequest(instanceId, workloadId),
            PoolPluginJson.Default.WorkloadsEndpointRequest,
            PoolPluginJson.Default.WorkloadEndpointResponse,
            cancellationToken).ConfigureAwait(false);
        return answer.Host;
    }
}
