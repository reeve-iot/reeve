using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolWorkloadObservationView(Guid ownerId, HostCalls calls) : IWorkloadObservationView
{
    public async ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default) =>
        await calls.CallAsync(
            HostTargets.ObservationFreshness,
            new ObservationFreshnessRequest(ownerId, instanceId),
            PoolPluginJson.Default.ObservationFreshnessRequest,
            PoolPluginJson.Default.ObservationFreshness,
            ct).ConfigureAwait(false);

    public async ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default)
    {
        var timeoutMs = PoolTimeouts.ToCatchUpMilliseconds(timeout);
        return await calls.CallAsync(
            HostTargets.ObservationCatchUp,
            new ObservationCatchUpRequest(ownerId, instanceId, timeoutMs),
            PoolPluginJson.Default.ObservationCatchUpRequest,
            PoolPluginJson.Default.ObservationFreshness,
            ct,
            TimeSpan.FromMilliseconds(timeoutMs) + PoolHostServices.TimedCallMargin).ConfigureAwait(false);
    }

    public async ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default) =>
        await calls.CallAsync(
            HostTargets.ObservationCheckpoint,
            new ObservationCheckpointRequest(ownerId, instanceId),
            PoolPluginJson.Default.ObservationCheckpointRequest,
            PoolProtocolJson.Default.PoolEmpty,
            ct).ConfigureAwait(false);
}
