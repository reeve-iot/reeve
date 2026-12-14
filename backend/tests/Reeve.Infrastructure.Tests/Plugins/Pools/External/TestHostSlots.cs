using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

internal static class TestHostSlots
{
    internal const string Backend = "backend-a";

    internal static PoolHostSlots Over(IClusterSlots slots, TimeProvider time, PluginPoolsOptions pools, ILoggerFactory? loggers = null, ClusterMutexOptions? mutex = null, ClusterOptions? cluster = null, string backend = Backend) =>
        new(
            new Lazy<IClusterSlots>(slots),
            Options.Create(pools),
            Options.Create(mutex ?? new ClusterMutexOptions()),
            Options.Create(cluster ?? new ClusterOptions()),
            new ReplicaIdentity(backend),
            time,
            loggers is null ? NullLogger<PoolHostSlots>.Instance : loggers.CreateLogger<PoolHostSlots>());
}
