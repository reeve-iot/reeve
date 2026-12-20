using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics;

internal sealed partial class PooledPluginMeters : IPoolHostEndpoints, IDisposable
{
    public const int MaxMirroredProcesses = 20;

    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    private readonly ILogger<PooledPluginMeters> logger;
    private readonly Func<PoolReplicaId, string?> poolOf;
    private readonly Func<IPoolMembership> membership;
    private readonly CancellationTokenSource stopping = new();
    private readonly PeriodicTimer timer;
    private readonly Task sweeping;
    private int disposed;

    [SingleNodeState("The mirrors of the meters of the pool processes that report to this backend replica, one set per backend replica and pool and one mirror per pool process in it, dropped when the process leaves the pool's membership. A peer replica mirrors the meters of its own pool, and a restarted process starts with none.")]
    private readonly ConcurrentDictionary<PoolReplicaId, ProcessMirrors> replicas = new();

    public PooledPluginMeters(Func<PoolReplicaId, string?> poolOf, Func<IPoolMembership> membership, TimeProvider clock, ILogger<PooledPluginMeters> logger)
    {
        this.poolOf = poolOf;
        this.membership = membership;
        this.logger = logger;
        timer = new PeriodicTimer(SweepInterval, clock);
        sweeping = Task.Run(() => SweepLoopAsync(stopping.Token), CancellationToken.None);
    }

    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId)
    {
        var mirrors = new ProcessMirrors(() => LogMirroredProcessesFull(logger, poolOf(replicaId) ?? replicaId.ToString(), MaxMirroredProcesses));
        if (replicas.TryRemove(replicaId, out var previous))
        {
            previous.Dispose();
        }

        replicas[replicaId] = mirrors;
        handlers.Handle(
            MetricsTargets.Report,
            PoolPluginJson.Default.MetricsReport,
            PoolProtocolJson.Default.PoolEmpty,
            (report, context, _) =>
            {
                mirrors.Apply(CallerOf(context), report);
                if (report.Dropped > 0)
                {
                    LogDropped(logger, report.Dropped);
                }

                return Task.FromResult(new PoolEmpty());
            });
        handlers.Ended.Register(() =>
        {
            replicas.TryRemove(new KeyValuePair<PoolReplicaId, ProcessMirrors>(replicaId, mirrors));
            mirrors.Dispose();
        });
    }

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        foreach (var (replicaId, mirrors) in replicas)
        {
            if (mirrors.ProcessCount == 0 || poolOf(replicaId) is not { } poolId)
            {
                continue;
            }

            switch (await ReadMembersAsync(poolId, cancellationToken).ConfigureAwait(false))
            {
                case MembersRead.Known known:
                    mirrors.Keep(known.Silos);
                    if (mirrors.ReadabilityChanged(true))
                    {
                        LogMembershipReadable(logger, poolId);
                    }

                    break;
                case MembersRead.Unreadable unreadable:
                    if (mirrors.ReadabilityChanged(false))
                    {
                        LogMembershipUnreadable(logger, poolId, unreadable.Reason);
                    }

                    break;
                default:
                    throw new InvalidOperationException("The membership read is not a known case.");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        stopping.Cancel();
        timer.Dispose();
        sweeping.GetAwaiter().GetResult();
        stopping.Dispose();
        foreach (var mirrors in replicas.Values)
        {
            mirrors.Dispose();
        }

        replicas.Clear();
    }

    private static string CallerOf(PoolRequestContext context) =>
        context.Meta.GetValueOrDefault(PoolRequestMeta.Caller)
            ?? throw new PoolCallException(PoolCallCodes.MalformedRequest, "A metrics report does not name the pool process that sends it.");

    private static bool Listed(SiloStatus status) => status switch
    {
        SiloStatus.Created or SiloStatus.Joining or SiloStatus.Active or SiloStatus.ShuttingDown or SiloStatus.Stopping => true,
        SiloStatus.None or SiloStatus.Dead => false,
        _ => throw new InvalidOperationException($"The silo status {status} is not a known case."),
    };

    private async Task SweepLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await SweepAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogSweepFailed(logger, exception);
        }
    }

    private async Task<MembersRead> ReadMembersAsync(string poolId, CancellationToken cancellationToken)
    {
        try
        {
            var table = await membership().ReadAllAsync(poolId, cancellationToken).ConfigureAwait(false);
            return new MembersRead.Known([.. table.Members.Where(member => Listed(member.Item1.Status)).Select(member => member.Item1.SiloAddress.ToParsableString())]);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            return new MembersRead.Unreadable(exception.Message);
        }
    }

    private abstract record MembersRead
    {
        public sealed record Known(HashSet<string> Silos) : MembersRead;

        public sealed record Unreadable(string Reason) : MembersRead;
    }

    private sealed class ProcessMirrors(Action announceFull) : IDisposable
    {
        private readonly Lock gate = new();
        private readonly Dictionary<string, ProcessMirror> processes = [];
        private bool unreadable;
        private bool fullAnnounced;
        private bool disposed;

        public int ProcessCount
        {
            get
            {
                lock (gate)
                {
                    return processes.Count;
                }
            }
        }

        public void Apply(string process, MetricsReport report)
        {
            MirroredMeters? target;
            MirroredMeters? replaced = null;
            var announce = false;
            lock (gate)
            {
                if (disposed)
                {
                    throw MirroredMeters.Released();
                }

                if (processes.TryGetValue(process, out var held) && held.Incarnation != report.Incarnation)
                {
                    replaced = held.Meters;
                    processes.Remove(process);
                }

                if (!processes.TryGetValue(process, out var current))
                {
                    if (processes.Count >= MaxMirroredProcesses)
                    {
                        announce = !fullAnnounced;
                        fullAnnounced = true;
                    }
                    else
                    {
                        current = new ProcessMirror(report.Incarnation, new MirroredMeters(process));
                        processes.Add(process, current);
                    }
                }

                target = current?.Meters;
            }

            replaced?.Dispose();
            if (target is null)
            {
                if (announce)
                {
                    announceFull();
                }

                throw new PoolCallException(PoolCallCodes.Busy, $"The pool already has {MaxMirroredProcesses} processes reporting meters to this backend replica, so a new one is refused until a process that left the pool is released at the next sweep.");
            }

            try
            {
                target.Apply(report);
            }
            catch (PoolCallException)
            {
                Forget(process, target);
                throw;
            }
        }

        private void Forget(string process, MirroredMeters target)
        {
            lock (gate)
            {
                if (target.MeterCount > 0 || !processes.TryGetValue(process, out var held) || !ReferenceEquals(held.Meters, target))
                {
                    return;
                }

                processes.Remove(process);
            }

            target.Dispose();
        }

        public void Keep(HashSet<string> silos)
        {
            List<MirroredMeters> departed;
            lock (gate)
            {
                var gone = processes.Where(entry => !silos.Contains(entry.Key)).ToList();
                foreach (var entry in gone)
                {
                    processes.Remove(entry.Key);
                }

                departed = [.. gone.Select(entry => entry.Value.Meters)];
                if (processes.Count < MaxMirroredProcesses)
                {
                    fullAnnounced = false;
                }
            }

            foreach (var meters in departed)
            {
                meters.Dispose();
            }
        }

        public bool ReadabilityChanged(bool readable)
        {
            lock (gate)
            {
                var changed = unreadable == readable;
                unreadable = !readable;
                return changed;
            }
        }

        public void Dispose()
        {
            List<MirroredMeters> held;
            lock (gate)
            {
                disposed = true;
                held = [.. processes.Values.Select(entry => entry.Meters)];
                processes.Clear();
            }

            foreach (var meters in held)
            {
                meters.Dispose();
            }
        }
    }

    private sealed record ProcessMirror(Guid Incarnation, MirroredMeters Meters);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool dropped {Dropped} plugin measurements before they reached the backend.")]
    private static partial void LogDropped(ILogger logger, long dropped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool {PoolId} already has {Cap} processes reporting plugin meters to this backend replica, so a report of a further process is refused with busy; a process that left the pool is released at the next sweep, and this warning is logged again after the pool drops below the cap.")]
    private static partial void LogMirroredProcessesFull(ILogger logger, string poolId, int cap);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The membership of the pool {PoolId} could not be read, so the mirrored meters of a pool process that left it stay until it can: {Reason}")]
    private static partial void LogMembershipUnreadable(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The membership of the pool {PoolId} can be read again.")]
    private static partial void LogMembershipReadable(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The sweep of the mirrored plugin meters failed and the meters of a pool process that left its pool are no longer dropped.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
