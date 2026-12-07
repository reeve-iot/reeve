using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Leases;

internal sealed partial class PooledLeases(
    PoolCalls calls,
    IOptions<ClusterMutexOptions> mutexOptions,
    TimeProvider timeProvider,
    ILogger<PooledLeases> logger,
    IHostApplicationLifetime lifetime) : IPooledBindingCleanup
{
    private const string NotAcknowledged = "it did not acknowledge a lost connection lease";

    private static readonly object UnboundMark = new();

    private readonly Lock gate = new();

    [SingleNodeState("The bindings of this process whose leases were released because the binding ended. A peer replica ends its own bindings, and a restarted process starts with none because it holds no binding.")]
    private readonly ConditionalWeakTable<PooledBinding, object> unbound = [];

    [SingleNodeState("The leases of this process that its pool has not yet acknowledged as lost. A peer replica tracks its own, and a restarted process forgets them while the leases end at the time to live of their mutex.")]
    private readonly Dictionary<PooledBinding, List<Entry>> lostPending = [];

    [SingleNodeState("The connection leases this process holds on behalf of the instances bound to its own pool replica. A restarted process forgets them, and they end at the time to live of their mutex.")]
    private readonly Dictionary<PooledBinding, Dictionary<string, Entry>> table = [];

    public async Task<LeaseAcquireResponse> AcquireAsync(PooledBinding binding, string resourceId, CancellationToken cancellationToken)
    {
        if (HeldBy(binding) >= LeaseWireLimits.MaxLeasesPerInstance)
        {
            throw LimitReached();
        }

        var acquired = await HostEndpoints.Facade<IPluginConnectionOwnership>(binding)
            .TryAcquireAsync(resourceId, cancellationToken)
            .ConfigureAwait(false);
        if (acquired is null)
        {
            return new LeaseAcquireResponse(null, 0);
        }

        var entered = false;
        try
        {
            if (acquired is not ITimedConnectionLease timed)
            {
                throw new PoolCallException(HostFaultCodes.HostFailed, "The connection lease does not tell how long it stays valid.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var replicaLost = calls.LostOf(binding.ReplicaId)
                ?? throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {binding.SubjectId:N} is not bound to a running pool replica.");
            var validForMs = WholeMilliseconds(timed.RemainingValidity);
            if (validForMs <= 0 || timed.Lost.IsCancellationRequested)
            {
                return new LeaseAcquireResponse(null, 0);
            }

            var entry = new Entry(Guid.NewGuid().ToString("N"), binding, timed, binding.ReplicaId, timeProvider.GetTimestamp(), replicaLost);
            Enter(entry);
            entered = true;
            Arm(entry);
            return new LeaseAcquireResponse(entry.Id, validForMs);
        }
        finally
        {
            if (!entered)
            {
                await DisposeQuietlyAsync(acquired, binding.SubjectId).ConfigureAwait(false);
            }
        }
    }

    public LeaseCheckResponse Check(PooledBinding binding, IReadOnlyList<string> leaseIds)
    {
        if (leaseIds.Count > LeaseWireLimits.MaxLeasesPerInstance)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, $"A check lists {leaseIds.Count} connection leases, more than the {LeaseWireLimits.MaxLeasesPerInstance} one instance may hold.");
        }

        var candidates = new List<Entry>();
        lock (gate)
        {
            if (table.TryGetValue(binding, out var entries))
            {
                foreach (var id in leaseIds.Distinct(StringComparer.Ordinal))
                {
                    if (entries.TryGetValue(id, out var entry))
                    {
                        candidates.Add(entry);
                    }
                }
            }
        }

        var valid = new List<(Entry Entry, int ValidForMs)>();
        foreach (var entry in candidates)
        {
            var validForMs = WholeMilliseconds(entry.Lease.RemainingValidity);
            if (validForMs > 0 && !entry.Lease.Lost.IsCancellationRequested)
            {
                valid.Add((entry, validForMs));
            }
        }

        var held = new List<LeaseValidity>();
        lock (gate)
        {
            var listedAt = timeProvider.GetTimestamp();
            foreach (var (entry, validForMs) in valid)
            {
                if (!entry.Removed)
                {
                    entry.ListedAt = listedAt;
                    held.Add(new LeaseValidity(entry.Id, validForMs));
                }
            }
        }

        return new LeaseCheckResponse(held);
    }

    public async Task ReleaseAsync(PooledBinding binding, string leaseId)
    {
        Entry? entry;
        lock (gate)
        {
            entry = table.TryGetValue(binding, out var entries) && entries.TryGetValue(leaseId, out var found) && Remove(found) ? found : null;
        }

        if (entry is null)
        {
            return;
        }

        Finish(entry);
        await entry.Lease.DisposeAsync().ConfigureAwait(false);
    }

    public void Unbound(PooledBinding binding)
    {
        if (binding.Kind != PooledBindingKind.Instance)
        {
            return;
        }

        List<Entry> removed;
        lock (gate)
        {
            unbound.AddOrUpdate(binding, UnboundMark);
            if (!table.TryGetValue(binding, out var entries))
            {
                return;
            }

            removed = [.. entries.Values];
            foreach (var entry in removed)
            {
                Remove(entry);
            }
        }

        foreach (var entry in removed)
        {
            Finish(entry);
        }

        Start(() => ReleaseUnboundAsync(binding.SubjectId, removed), binding.SubjectId);
    }

    public int HeldBy(PooledBinding binding)
    {
        lock (gate)
        {
            return table.TryGetValue(binding, out var entries) ? entries.Count : 0;
        }
    }

    private static int WholeMilliseconds(TimeSpan validity) =>
        validity <= TimeSpan.Zero ? 0 : (int)Math.Min(int.MaxValue, validity.Ticks / TimeSpan.TicksPerMillisecond);

    private static PoolCallException LimitReached() =>
        HostLimitRefusal.Reached(HostLimitResources.Leases, LeaseWireLimits.MaxLeasesPerInstance);

    private static async Task WhenCancelledAsync(CancellationToken token, Task? alsoEnds = null)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);
        await (alsoEnds is null ? cancelled.Task : Task.WhenAny(cancelled.Task, alsoEnds)).ConfigureAwait(false);
    }

    private void Enter(Entry entry)
    {
        PoolCallException? refusal = null;
        lock (gate)
        {
            if (unbound.TryGetValue(entry.Binding, out _))
            {
                refusal = new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {entry.Binding.SubjectId:N} is no longer bound to a running pool replica.");
            }
            else
            {
                if (!table.TryGetValue(entry.Binding, out var entries))
                {
                    table[entry.Binding] = entries = [];
                }

                if (entries.Count >= LeaseWireLimits.MaxLeasesPerInstance)
                {
                    refusal = LimitReached();
                }
                else
                {
                    entries[entry.Id] = entry;
                }
            }
        }

        if (refusal is not null)
        {
            throw refusal;
        }
    }

    private bool Remove(Entry entry)
    {
        if (entry.Removed || !table.TryGetValue(entry.Binding, out var entries) || !entries.Remove(entry.Id))
        {
            return false;
        }

        if (entries.Count == 0)
        {
            table.Remove(entry.Binding);
        }

        entry.Removed = true;
        return true;
    }

    private static void Finish(Entry entry)
    {
        entry.Timer?.Dispose();
        entry.Gone.TrySetResult();
    }

    private bool TakeOut(Entry entry)
    {
        bool removed;
        lock (gate)
        {
            removed = Remove(entry);
        }

        if (removed)
        {
            Finish(entry);
        }

        return removed;
    }

    private void Arm(Entry entry)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            ArmCore(entry);
            return;
        }

        using var flow = ExecutionContext.SuppressFlow();
        ArmCore(entry);
    }

    private void ArmCore(Entry entry)
    {
        StartTimer(entry);
        entry.Lease.Lost.Register(() => OnLost(entry));
    }

    private void StartTimer(Entry entry)
    {
        lock (gate)
        {
            if (!entry.Removed)
            {
                entry.Timer = timeProvider.CreateTimer(ExpireUnlisted, entry, mutexOptions.Value.TimeToLive, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void ExpireUnlisted(object? state)
    {
        var entry = (Entry)state!;
        var timeToLive = mutexOptions.Value.TimeToLive;
        TimeSpan remaining;
        ITimer? timer;
        bool expired;
        lock (gate)
        {
            if (entry.Removed)
            {
                return;
            }

            var elapsed = timeProvider.GetElapsedTime(entry.ListedAt);
            expired = elapsed >= timeToLive;
            remaining = timeToLive - elapsed;
            timer = entry.Timer;
            if (expired)
            {
                Remove(entry);
            }
        }

        if (!expired)
        {
            timer?.Change(remaining, Timeout.InfiniteTimeSpan);
            return;
        }

        Finish(entry);
        LogUnlisted(logger, entry.Id, entry.Binding.SubjectId, timeToLive);
        Start(() => DisposeQuietlyAsync(entry.Lease, entry.Binding.SubjectId), entry.Binding.SubjectId);
    }

    private void OnLost(Entry entry)
    {
        var first = false;
        lock (gate)
        {
            if (entry.Removed)
            {
                return;
            }

            if (!lostPending.TryGetValue(entry.Binding, out var pending))
            {
                lostPending[entry.Binding] = pending = [];
                first = true;
            }

            pending.Add(entry);
        }

        if (first)
        {
            Start(() => TellLostAsync(entry.Binding), entry.Binding.SubjectId);
        }
    }

    private async Task TellLostAsync(PooledBinding binding)
    {
        await Task.Delay(PooledLeaseLimits.LossBatchWindow, timeProvider, CancellationToken.None).ConfigureAwait(false);
        List<Entry> lost;
        lock (gate)
        {
            lost = lostPending.Remove(binding, out var pending) ? [.. pending.Where(entry => !entry.Removed)] : [];
        }

        if (lost.Count == 0)
        {
            return;
        }

        var instanceId = binding.SubjectId;
        var told = await TellPoolAsync(lost[0].ReplicaId, instanceId, [.. lost.Select(entry => entry.Id)]).ConfigureAwait(false);
        if (told == Told.Acknowledged)
        {
            LogLostAcknowledged(logger, instanceId);
            return;
        }

        if (told == Told.HostStopping)
        {
            return;
        }

        foreach (var entry in lost)
        {
            await WhenCancelledAsync(entry.ReplicaLost, entry.Gone.Task).ConfigureAwait(false);
            if (HostStopping(instanceId))
            {
                return;
            }

            if (TakeOut(entry))
            {
                await DisposeQuietlyAsync(entry.Lease, instanceId).ConfigureAwait(false);
            }
        }
    }

    private async Task ReleaseUnboundAsync(Guid instanceId, List<Entry> removed)
    {
        var running = new List<Entry>();
        foreach (var entry in removed)
        {
            if (entry.ReplicaLost.IsCancellationRequested)
            {
                if (!HostStopping(instanceId))
                {
                    await DisposeQuietlyAsync(entry.Lease, instanceId).ConfigureAwait(false);
                }
            }
            else
            {
                running.Add(entry);
            }
        }

        if (running.Count == 0)
        {
            return;
        }

        var told = await TellPoolAsync(running[0].ReplicaId, instanceId, [.. running.Select(entry => entry.Id)]).ConfigureAwait(false);
        if (told == Told.HostStopping)
        {
            return;
        }

        foreach (var entry in running)
        {
            if (told != Told.Acknowledged)
            {
                await WhenCancelledAsync(entry.ReplicaLost).ConfigureAwait(false);
                if (HostStopping(instanceId))
                {
                    continue;
                }
            }

            await DisposeQuietlyAsync(entry.Lease, instanceId).ConfigureAwait(false);
        }
    }

    private async Task<Told> TellPoolAsync(PoolReplicaId replicaId, Guid instanceId, IReadOnlyList<string> leaseIds)
    {
        if (!calls.IsPublished(replicaId))
        {
            return Told.NoPool;
        }

        try
        {
            await calls.CallAsync(
                replicaId,
                LeaseTargets.Lost,
                new LeaseLostNotice(instanceId, leaseIds),
                PoolLeaseJson.Default.LeaseLostNotice,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(PooledLeaseLimits.LossDeliveryDeadline, Class: PoolCallClass.Reserved),
                CancellationToken.None).ConfigureAwait(false);
            return Told.Acknowledged;
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            return Told.Acknowledged;
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded && !calls.IsPublished(replicaId))
        {
            return Told.NoPool;
        }
        catch (Exception exception)
        {
            if (HostStopping(instanceId))
            {
                return Told.HostStopping;
            }

            LogNotAcknowledged(logger, exception, instanceId);
            calls.Abandon(replicaId, NotAcknowledged);
            return Told.NotAcknowledged;
        }
    }

    private bool HostStopping(Guid instanceId)
    {
        if (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return false;
        }

        LogLeftAtHostStop(logger, instanceId);
        return true;
    }

    private async Task DisposeQuietlyAsync(IAsyncDisposable lease, Guid instanceId)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogDisposeFailed(logger, exception, instanceId);
        }
    }

    private void Start(Func<Task> work, Guid instanceId) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogBackgroundFailed(logger, exception, instanceId);
            }
        });

    [LoggerMessage(Level = LogLevel.Warning, Message = "The connection lease {LeaseId} of the plugin instance {InstanceId:N} was released because no check from its pool listed it for {TimeToLive}.")]
    private static partial void LogUnlisted(ILogger logger, string leaseId, Guid instanceId, TimeSpan timeToLive);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool did not acknowledge that a connection lease of the plugin instance {InstanceId:N} is lost; its replica is abandoned.")]
    private static partial void LogNotAcknowledged(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The pool acknowledged that a connection lease of the plugin instance {InstanceId:N} is lost.")]
    private static partial void LogLostAcknowledged(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A connection lease of the plugin instance {InstanceId:N} is left to lapse because the host is stopping.")]
    private static partial void LogLeftAtHostStop(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A connection lease of the plugin instance {InstanceId:N} could not be released.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Handling the connection leases of the plugin instance {InstanceId:N} in the background failed.")]
    private static partial void LogBackgroundFailed(ILogger logger, Exception exception, Guid instanceId);

    private enum Told
    {
        Acknowledged,
        NoPool,
        NotAcknowledged,
        HostStopping,
    }

    private sealed class Entry(string id, PooledBinding binding, ITimedConnectionLease lease, PoolReplicaId replicaId, long listedAt, CancellationToken replicaLost)
    {
        public string Id { get; } = id;

        public PooledBinding Binding { get; } = binding;

        public ITimedConnectionLease Lease { get; } = lease;

        public PoolReplicaId ReplicaId { get; } = replicaId;

        public CancellationToken ReplicaLost { get; } = replicaLost;

        public TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long ListedAt { get; set; } = listedAt;

        public ITimer? Timer { get; set; }

        public bool Removed
        {
            get => Volatile.Read(ref removed);
            set => Volatile.Write(ref removed, value);
        }

        private bool removed;
    }
}
