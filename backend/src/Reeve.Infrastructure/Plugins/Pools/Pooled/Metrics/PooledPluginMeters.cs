using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics;

internal sealed partial class PooledPluginMeters(ILogger<PooledPluginMeters> logger) : IPoolHostEndpoints, IDisposable
{
    [SingleNodeState("The mirrors of the meters of this process's own pool replica, one per backend replica and pool, replaced when the pool process changes. A peer replica mirrors the meters of its own pool, and a restarted process starts with none.")]
    private readonly ConcurrentDictionary<PoolReplicaId, MirrorSlot> replicas = new();

    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId)
    {
        var mirrors = new MirrorSlot();
        if (replicas.TryRemove(replicaId, out var previous))
        {
            previous.Dispose();
        }

        replicas[replicaId] = mirrors;
        handlers.Handle(
            MetricsTargets.Report,
            PoolPluginJson.Default.MetricsReport,
            PoolProtocolJson.Default.PoolEmpty,
            (report, _, _) =>
            {
                mirrors.Apply(report);
                if (report.Dropped > 0)
                {
                    LogDropped(logger, report.Dropped);
                }

                return Task.FromResult(new PoolEmpty());
            });
        handlers.Ended.Register(() =>
        {
            replicas.TryRemove(new KeyValuePair<PoolReplicaId, MirrorSlot>(replicaId, mirrors));
            mirrors.Dispose();
        });
    }

    public void Dispose()
    {
        foreach (var mirrors in replicas.Values)
        {
            mirrors.Dispose();
        }

        replicas.Clear();
    }

    private sealed class MirrorSlot : IDisposable
    {
        private readonly Lock gate = new();
        private MirroredMeters mirrors = new();
        private Guid incarnation;
        private bool disposed;

        public void Apply(MetricsReport report)
        {
            MirroredMeters target;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                if (report.Incarnation != incarnation)
                {
                    mirrors.Dispose();
                    mirrors = new MirroredMeters();
                    incarnation = report.Incarnation;
                }

                target = mirrors;
            }

            target.Apply(report);
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                mirrors.Dispose();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool dropped {Dropped} plugin measurements before they reached the backend.")]
    private static partial void LogDropped(ILogger logger, long dropped);
}
