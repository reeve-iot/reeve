using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Tests;

internal sealed class NoHostReplicas : IHostReplicas
{
    public static readonly NoHostReplicas Instance = new();

    public bool Complete => true;

    public IReadOnlyList<LiveReplica> Live => [];

    public LiveReplica? For(Guid instanceId, LiveReplica? except = null) => null;

    public LiveReplica? Find(string replicaId) => null;

    public void Unreachable(LiveReplica replica)
    {
    }

    public Task ReadAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
