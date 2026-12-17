using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal interface IPoolFileOffers
{
    ValueTask<PoolFileOffer> ForAsync(
        PoolReplica replica, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken);

    ValueTask<PoolFileOffer> ForAsync(
        PoolReplicaId replicaId, string poolId, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken);
}

internal readonly record struct PoolFileOffer(string AssemblyPath, string FilesDigest);

internal sealed partial class PoolFileOffers(IPluginFileLists lists, ILogger<PoolFileOffers> logger, Func<IPooledTypePaths>? paths = null) : IPoolFileOffers
{
    [SingleNodeState("The builds this process named to its own pool replicas, dropped with each replica's session. A peer replica names builds to the replicas connected to it, and a restarted process starts with none and names each build again before a pool asks for it.")]
    private readonly ConcurrentDictionary<PoolReplicaId, ReplicaOffers> replicas = new();

    public ValueTask<PoolFileOffer> ForAsync(
        PoolReplica replica, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken) =>
        ForAsync(replica.ReplicaId, replica.PoolId, pluginTypeId, assemblyPath, cancellationToken);

    public async ValueTask<PoolFileOffer> ForAsync(
        PoolReplicaId replicaId, string poolId, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        var list = await lists.OfAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        if (replicas.TryGetValue(replicaId, out var offers) && offers.TryAdd(pluginTypeId, list) && logger.IsEnabled(LogLevel.Information))
        {
            var bytes = list.Files.Sum(file => file.Size);
            LogOffered(logger, poolId, pluginTypeId, list.Files.Count, bytes, list.Digest);
        }

        return new PoolFileOffer(list.EntryPath, list.Digest);
    }

    [SingleNodeState("The newest list this process computed for each loaded plugin type, so that a pool can read a build by its digest from any replica. A peer replica computes its own, and a restarted process computes again on the next read.")]
    private readonly ConcurrentDictionary<string, PluginFileList> computed = new(StringComparer.OrdinalIgnoreCase);

    internal async ValueTask<PluginFileList?> FindByDigestAsync(PoolReplicaId asking, string pluginTypeId, string digest, CancellationToken cancellationToken)
    {
        if (paths?.Invoke().PathOf(pluginTypeId, asking) is not { } path)
        {
            return null;
        }

        if (computed.TryGetValue(pluginTypeId, out var held) && held.Digest == digest)
        {
            return held;
        }

        var list = await lists.OfAsync(path, cancellationToken).ConfigureAwait(false);
        computed[pluginTypeId] = list;
        return list.Digest == digest ? list : null;
    }

    internal IDisposable Begin(PoolReplicaId replicaId)
    {
        var offers = new ReplicaOffers(this, replicaId);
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
        private readonly Lock gate = new();
        private readonly Dictionary<string, PluginFileList> kept = new(StringComparer.OrdinalIgnoreCase);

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
                return kept.TryAdd(KeyOf(pluginTypeId, list.Digest), list);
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
                kept.Clear();
            }

            owner.replicas.TryRemove(new KeyValuePair<PoolReplicaId, ReplicaOffers>(replicaId, this));
        }

        private static string KeyOf(string pluginTypeId, string digest) => $"{digest}/{pluginTypeId}";
    }
}
