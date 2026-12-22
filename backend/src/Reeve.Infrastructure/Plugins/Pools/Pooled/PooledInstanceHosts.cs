using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal readonly record struct InstanceAdmission(InstanceReading Reading, string? Refusal, bool JustRead);

internal sealed partial class PooledInstanceHosts : IPooledInstanceHosts
{
    public static readonly TimeSpan RereadInterval = TimeSpan.FromSeconds(5);

    private readonly IPooledInstanceFacts facts;
    private readonly IPooledInstanceAssembly assembly;
    private readonly PooledBindings bindings;
    private readonly IReplicaIdentity replica;
    private readonly TimeProvider clock;
    private readonly ILogger<PooledInstanceHosts> logger;
    private readonly Lock readGate = new();

    [SingleNodeState("The host services and event sinks this process built for the plugin instances it was asked to serve. A peer replica builds its own from the same rows, and a restarted process builds them again on the first call.")]
    private readonly ConcurrentDictionary<Guid, Slot> slots = new();

    [SingleNodeState("The rows this process read in the last seconds before it refused a call, so that a caller that repeats a refused call does not repeat the read. A peer replica reads for the calls it refuses itself, and a restarted process reads again.")]
    private readonly ConcurrentDictionary<Guid, RowRead> reads = new();

    public PooledInstanceHosts(
        IPooledInstanceFacts facts,
        IPooledInstanceAssembly assembly,
        PooledBindings bindings,
        IReplicaIdentity replica,
        TimeProvider clock,
        ILogger<PooledInstanceHosts> logger)
    {
        this.facts = facts;
        this.assembly = assembly;
        this.bindings = bindings;
        this.replica = replica;
        this.clock = clock;
        this.logger = logger;
        facts.Changed += DropAllUnserved;
    }

    public async ValueTask<PooledInstanceHost> GetAsync(Guid instanceId, string? askingPoolId, CancellationToken cancellationToken)
    {
        while (true)
        {
            var admission = await AdmitAsync(instanceId, askingPoolId, cancellationToken).ConfigureAwait(false);
            if (admission.Refusal is { } refusal)
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, refusal);
            }

            if (Standing(instanceId, admission) is { } host)
            {
                return host;
            }

            await BuildAsync(instanceId, askingPoolId, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<InstanceAdmission> AdmitAsync(Guid instanceId, string? askingPoolId, CancellationToken cancellationToken)
    {
        var current = facts.Current(instanceId);
        var recent = RecentRead(instanceId);
        var settled = Settled(recent, current);
        var known = settled ?? current;
        if (InstanceRefusals.Of(instanceId, known.Facts, askingPoolId) is not { } refusal)
        {
            return new InstanceAdmission(known, null, JustRead: false);
        }

        if (settled is not null || (recent is not null && recent.Seen != current.Facts))
        {
            return Refused(instanceId, known, refusal, justRead: false);
        }

        var read = StartRead(instanceId, current.Facts, out var started);
        var stored = await read.Rows.WaitAsync(cancellationToken).ConfigureAwait(false);
        return InstanceRefusals.Of(instanceId, stored.Facts, askingPoolId) is { } confirmed
            ? Refused(instanceId, stored, confirmed, started)
            : new InstanceAdmission(stored, null, started);
    }

    internal async Task<CreateInstanceRequest> StartAsync(
        Guid instanceId, string poolId, PooledPluginFactory factory, Func<AssembledInstance, Task<AssembledSpec>> issue, CancellationToken cancellationToken)
    {
        var slot = slots.GetOrAdd(instanceId, static _ => new Slot());
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = await AdmitAsync(instanceId, poolId, cancellationToken).ConfigureAwait(false);
            if (admission.Refusal is { } refusal)
            {
                throw InstanceSpecAdmission.Unavailable(refusal);
            }

            var assembled = await assembly.AssembleAsync(instanceId, admission.Reading, factory, cancellationToken).ConfigureAwait(false);
            AssembledSpec spec;
            try
            {
                spec = await issue(assembled).ConfigureAwait(false);
            }
            catch
            {
                await DisposeAsync(assembled).ConfigureAwait(false);
                throw;
            }

            var entry = await KeepAsync(slot, instanceId, admission.Reading.Facts!, spec.Binding, assembled).ConfigureAwait(false);
            var after = await AdmitAsync(instanceId, poolId, cancellationToken).ConfigureAwait(false);
            if (after.Refusal is not null || after.Reading.Facts != entry.BuiltFrom)
            {
                Drop(slot, instanceId, entry);
                throw InstanceSpecAdmission.Unavailable($"Plugin instance {instanceId} changed while its spec was assembled; the next ensure asks again.");
            }

            return spec.Request;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private async Task BuildAsync(Guid instanceId, string? askingPoolId, CancellationToken cancellationToken)
    {
        var slot = slots.GetOrAdd(instanceId, static _ => new Slot());
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = await AdmitAsync(instanceId, askingPoolId, cancellationToken).ConfigureAwait(false);
            if (admission.Refusal is not null || Standing(instanceId, admission) is not null)
            {
                return;
            }

            var builtFrom = admission.Reading.Facts!;
            var assembled = await assembly.AssembleAsync(instanceId, admission.Reading, null, cancellationToken).ConfigureAwait(false);
            var binding = new PooledBinding(
                PooledBindingKind.Instance, builtFrom.PluginTypeId, instanceId, PoolHostObservers.IdOf(replica.ReplicaId, builtFrom.PoolId!), assembled.Services);
            bindings.Bind(binding);
            await KeepAsync(slot, instanceId, builtFrom, binding, assembled).ConfigureAwait(false);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private async Task<Entry> KeepAsync(Slot slot, Guid instanceId, InstanceRowFacts builtFrom, PooledBinding binding, AssembledInstance assembled)
    {
        var entry = new Entry(builtFrom, new PooledInstanceHost(binding, assembled.Sink));
        _ = binding.Ended.Register(() => _ = DisposeAsync(assembled));
        await assembly.ActivateAsync(instanceId).ConfigureAwait(false);
        Volatile.Write(ref slot.Entry, entry);
        return entry;
    }

    private PooledInstanceHost? Standing(Guid instanceId, InstanceAdmission admission) =>
        slots.TryGetValue(instanceId, out var slot)
        && Volatile.Read(ref slot.Entry) is { } entry
        && entry.BuiltFrom == admission.Reading.Facts
        && !entry.Host.Binding.Ended.IsCancellationRequested
            ? entry.Host
            : null;

    private InstanceAdmission Refused(Guid instanceId, InstanceReading reading, string refusal, bool justRead)
    {
        if (justRead)
        {
            LogRefused(logger, refusal);
        }

        DropUnserved(instanceId, reading.Facts);
        return new InstanceAdmission(reading, refusal, justRead);
    }

    private void DropAllUnserved()
    {
        foreach (var instanceId in slots.Keys)
        {
            var current = facts.Current(instanceId);
            DropUnserved(instanceId, (Settled(RecentRead(instanceId), current) ?? current).Facts);
        }
    }

    private void DropUnserved(Guid instanceId, InstanceRowFacts? known)
    {
        if (slots.TryGetValue(instanceId, out var slot)
            && Volatile.Read(ref slot.Entry) is { } entry
            && InstanceRefusals.Of(instanceId, known, entry.BuiltFrom.PoolId) is not null)
        {
            Drop(slot, instanceId, entry);
        }
    }

    private void Drop(Slot slot, Guid instanceId, Entry entry)
    {
        if (Interlocked.CompareExchange(ref slot.Entry, null, entry) == entry)
        {
            bindings.Unbind(entry.Host.Binding);
            _ = assembly.RetireAsync(instanceId);
        }
    }

    private RowRead? RecentRead(Guid instanceId) =>
        reads.TryGetValue(instanceId, out var read) && IsRecent(read) ? read : null;

    private bool IsRecent(RowRead read) => clock.GetElapsedTime(read.StartedAt) < RereadInterval;

    private static InstanceReading? Settled(RowRead? recent, InstanceReading current) =>
        recent is { Rows.IsCompletedSuccessfully: true } && recent.Seen == current.Facts ? recent.Rows.Result : null;

    private RowRead StartRead(Guid instanceId, InstanceRowFacts? seen, out bool started)
    {
        lock (readGate)
        {
            started = false;
            if (RecentRead(instanceId) is { } recent)
            {
                return recent;
            }

            foreach (var expired in reads.Where(pair => !IsRecent(pair.Value)).ToList())
            {
                reads.TryRemove(expired);
            }

            started = true;
            return reads[instanceId] = new RowRead(clock.GetTimestamp(), seen, Task.Run(() => facts.LoadAsync(instanceId, CancellationToken.None)));
        }
    }

    private async Task DisposeAsync(AssembledInstance assembled)
    {
        foreach (var part in new object[] { assembled.Services, assembled.Sink })
        {
            try
            {
                if (part is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogDisposeFailed(logger, exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A pool was refused a plugin instance: {Refusal}")]
    private static partial void LogRefused(ILogger logger, string refusal);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Disposing a part of the host services of a plugin instance failed.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception);

    private sealed class Slot
    {
        public Entry? Entry;

        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed class Entry(InstanceRowFacts builtFrom, PooledInstanceHost host)
    {
        public InstanceRowFacts BuiltFrom { get; } = builtFrom;

        public PooledInstanceHost Host { get; } = host;
    }

    private sealed record RowRead(long StartedAt, InstanceRowFacts? Seen, Task<InstanceReading> Rows);
}
