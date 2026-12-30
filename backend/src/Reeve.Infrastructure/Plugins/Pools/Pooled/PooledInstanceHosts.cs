using System.Collections.Concurrent;
using System.Collections.Immutable;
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
    private long readsStarted;

    [SingleNodeState("The host services and event sinks this process built for the plugin instances it was asked to serve. A peer replica builds its own from the same rows, and a restarted process builds them again on the first call.")]
    private readonly ConcurrentDictionary<Guid, Slot> slots = new();

    [SingleNodeState("The rows this process read in the last seconds before it refused a call, so that a caller that repeats a refused call does not repeat the read. A peer replica reads for the calls it refuses itself, and a restarted process reads again.")]
    private readonly ConcurrentDictionary<Guid, ImmutableDictionary<Asker, RowRead>> reads = new();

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
        var asker = new Asker(askingPoolId);
        var known = Deciding(instanceId, current);
        if (InstanceRefusals.Of(instanceId, known.Facts, askingPoolId) is not { } refusal)
        {
            return new InstanceAdmission(known, null, JustRead: false);
        }

        if (RecentRead(instanceId, asker, current.Facts) is { Rows.IsCompletedSuccessfully: true })
        {
            return Refused(instanceId, known, refusal, justRead: false);
        }

        var read = StartRead(instanceId, asker, current.Facts, out var started);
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
            DropUnserved(instanceId, Deciding(instanceId, facts.Current(instanceId)).Facts);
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

    private InstanceReading Deciding(Guid instanceId, InstanceReading current)
    {
        RowRead? newest = null;
        if (reads.TryGetValue(instanceId, out var ofInstance))
        {
            foreach (var (_, read) in ofInstance)
            {
                if (read.Rows.IsCompletedSuccessfully && IsCurrent(read, current.Facts) && (newest is null || read.Number > newest.Number))
                {
                    newest = read;
                }
            }
        }

        return newest is null ? current : newest.Rows.Result;
    }

    private RowRead? RecentRead(Guid instanceId, Asker asker, InstanceRowFacts? seen) =>
        reads.TryGetValue(instanceId, out var ofInstance) && ofInstance.TryGetValue(asker, out var read) && IsCurrent(read, seen)
            ? read
            : null;

    private bool IsCurrent(RowRead read, InstanceRowFacts? seen) => IsRecent(read) && read.Seen == seen;

    private bool IsRecent(RowRead read) => clock.GetElapsedTime(read.StartedAt) < RereadInterval;

    private RowRead StartRead(Guid instanceId, Asker asker, InstanceRowFacts? seen, out bool started)
    {
        lock (readGate)
        {
            started = false;
            if (RecentRead(instanceId, asker, seen) is { } recent)
            {
                return recent;
            }

            foreach (var expired in reads.Where(pair => !pair.Value.Values.Any(IsRecent)).ToList())
            {
                reads.TryRemove(expired);
            }

            started = true;
            var read = new RowRead(++readsStarted, clock.GetTimestamp(), seen, Task.Run(() => facts.LoadAsync(instanceId, CancellationToken.None)));
            reads[instanceId] = reads.GetValueOrDefault(instanceId, ImmutableDictionary<Asker, RowRead>.Empty).SetItem(asker, read);
            return read;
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

    private readonly record struct Asker(string? PoolId);

    private sealed record RowRead(long Number, long StartedAt, InstanceRowFacts? Seen, Task<InstanceReading> Rows);
}
