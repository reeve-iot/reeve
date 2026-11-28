using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

internal sealed class PeerReplica
{
    public PeerReplica(MutexRig rig, ReplicaPhase phase = ReplicaPhase.Serving)
    {
        Phase = new FakePhase(phase);
        Provider = new ClusterMutexProvider(
            rig.Slots, Phase, rig.Clock, Options.Create(new ClusterOptions()), Options.Create(rig.Options), NullLogger<ClusterMutex>.Instance);
    }

    public FakePhase Phase { get; }

    public IClusterMutexProvider Provider { get; }
}
