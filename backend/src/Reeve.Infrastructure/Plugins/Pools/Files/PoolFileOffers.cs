using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal interface IPoolFileOffers
{
    ValueTask<PoolFileOffer> ForAsync(
        PoolReplica replica, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken);
}

internal readonly record struct PoolFileOffer(string AssemblyPath, string? FilesDigest);

internal sealed partial class PoolFileOffers(IPluginFileLists lists, ILogger<PoolFileOffers> logger) : IPoolFileOffers
{
    [SingleNodeState("The builds this process named to its own pool replicas, dropped with each replica's session. A peer replica names builds to the replicas connected to it, and a restarted process starts with none and names each build again before a pool asks for it.")]
    private readonly ConcurrentDictionary<PoolReplicaId, ReplicaOffers> replicas = new();

    public async ValueTask<PoolFileOffer> ForAsync(
        PoolReplica replica, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        if (!PoolIds.ConnectsFromOutside(replica.PoolId))
        {
            return new PoolFileOffer(assemblyPath, null);
        }

        var list = await lists.OfAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        if (replicas.TryGetValue(replica.ReplicaId, out var offers) && offers.TryAdd(pluginTypeId, list))
        {
            LogOffered(logger, replica.PoolId, pluginTypeId, list.Files.Count, list.Files.Sum(file => file.Size), list.Digest);
        }

        return new PoolFileOffer(list.EntryPath, list.Digest);
    }

    internal IDisposable Begin(PoolReplicaId replicaId)
    {
        var offers = new ReplicaOffers(this, replicaId);
        if (replicas.TryGetValue(replicaId, out var previous))
        {
            previous.Dispose();
        }

        replicas[replicaId] = offers;
        return offers;
    }

    internal PluginFileList? Find(PoolReplicaId replicaId, string pluginTypeId, string digest) =>
        replicas.TryGetValue(replicaId, out var offers) ? offers.Find(pluginTypeId, digest) : null;

    internal int KeptFor(PoolReplicaId replicaId) =>
        replicas.TryGetValue(replicaId, out var offers) ? offers.Count : 0;

    [LoggerMessage(Level = LogLevel.Information, Message = "Offered the plugin build of '{PluginTypeId}' to pool '{PoolId}': {Files} files, {Bytes} bytes, digest {Digest}.")]
    private static partial void LogOffered(ILogger logger, string poolId, string pluginTypeId, int files, long bytes, string digest);

    private sealed class ReplicaOffers(PoolFileOffers owner, PoolReplicaId replicaId) : IDisposable
    {
        private readonly object gate = new();
        private readonly Dictionary<string, PluginFileList> kept = new(StringComparer.OrdinalIgnoreCase);
        private bool closed;

        public int Count
        {
            get
            {
                lock (gate)
                {
                    return kept.Count;
                }
            }
        }

        public bool TryAdd(string pluginTypeId, PluginFileList list)
        {
            lock (gate)
            {
                return !closed && kept.TryAdd(KeyOf(pluginTypeId, list.Digest), list);
            }
        }

        public PluginFileList? Find(string pluginTypeId, string digest)
        {
            lock (gate)
            {
                return kept.GetValueOrDefault(KeyOf(pluginTypeId, digest));
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                kept.Clear();
            }

            owner.replicas.TryRemove(new KeyValuePair<PoolReplicaId, ReplicaOffers>(replicaId, this));
        }

        private static string KeyOf(string pluginTypeId, string digest) => $"{digest}/{pluginTypeId}";
    }
}
