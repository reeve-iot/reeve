using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Link;

internal sealed class LinkedReplicas(FrameLink link, TimeProvider clock) : IReplicaView
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private volatile LinkReplicaList known = new(false, []);

    public bool Complete => known.Complete;

    public IReadOnlyList<HostReplica> Live => known.Live;

    public HostReplica? For(Guid instanceId) => ReplicaChoice.For(instanceId, known.Live, replica => replica.ReplicaId);

    public void Take(LinkReplicaList list) => known = list;

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval, clock);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                Take(await link.CallAsync(
                    LinkTargets.Replicas,
                    new PoolEmpty(),
                    PoolProtocolJson.Default.PoolEmpty,
                    LinkJson.Default.LinkReplicaList,
                    new PoolCallOptions(PoolDeadlines.Call),
                    cancellationToken).ConfigureAwait(false));
            }
            catch (PoolCallException)
            {
            }
        }
    }
}
