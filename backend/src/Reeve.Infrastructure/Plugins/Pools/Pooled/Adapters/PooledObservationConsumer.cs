using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;

internal sealed class PooledObservationConsumer(IPooledInstance owner, InstanceFacts facts) : IAdapterObservationConsumer
{
    private readonly IReadOnlySet<string> observedDataKinds = facts.ObservedDataKinds!.ToHashSet(StringComparer.Ordinal);

    private readonly ObservedTelemetry observedTelemetry = (ObservedTelemetry)facts.ObservedTelemetry!.Value;

    public IReadOnlySet<string> ObservedDataKinds => observedDataKinds;

    public ObservedTelemetry ObservedTelemetry => observedTelemetry;

    public async ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observation);
        await owner.CallAsync(
            AdapterTargets.Observe,
            new ObserveRequest(owner.InstanceId, AdapterObservationWireMapping.ToWire(observation)),
            PoolPluginJson.Default.ObserveRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            ct).ConfigureAwait(false);
    }

    public async ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gap);
        await owner.CallAsync(
            AdapterTargets.Gap,
            new ObservationGapRequest(owner.InstanceId, gap.Instance, AdapterObservationWireMapping.ToWire(gap.Reason)),
            PoolPluginJson.Default.ObservationGapRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            ct).ConfigureAwait(false);
    }
}
