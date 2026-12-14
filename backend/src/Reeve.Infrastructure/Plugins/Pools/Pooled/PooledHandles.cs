using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledHandleLimits
{
    public const int MaxPerInstance = 64;

    public const int MaxUploadsPerInstance = 4;

    public const int MaxUploadsPerReplica = 16;

    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan UploadLifetime = TimeSpan.FromMinutes(15);
}

internal sealed record PooledHandleCap(string Resource, int Max);

internal interface IPooledHandleAbort
{
    void Abort();
}

internal interface IPooledHandleRelease
{
    void ReleaseNow();
}

internal sealed class PooledHandleUse<T>(T resource, Action release) : IDisposable
    where T : class
{
    private int released;

    public T Resource { get; } = resource;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
        {
            release();
        }
    }
}

internal sealed partial class PooledHandles(TimeProvider timeProvider, ILogger<PooledHandles> logger)
    : IPooledBindingCleanup, IAsyncDisposable, IDisposable
{
    private readonly object gate = new();

    [SingleNodeState("The handles the bindings of this process opened in this replica. A peer replica holds its own, a restarted process starts with none, and the pool that held the other end of a handle is gone with the process.")]
    private readonly Dictionary<PooledBinding, Dictionary<Guid, Entry>> table = [];

    [SingleNodeState("The handles of this process that are being closed. A peer replica closes its own, and a restarted process has none because the handles ended with it.")]
    private readonly HashSet<Entry> closing = [];

    [SingleNodeState("The bindings of this process whose handles were closed because the binding ended. A peer replica ends its own bindings, and a restarted process starts with none because it holds no binding.")]
    private readonly ConditionalWeakTable<PooledBinding, object> unbound = [];

    private bool disposed;

    public Guid Open(PooledBinding binding, IAsyncDisposable resource, bool closeWhenIdle, PooledHandleCap? cap = null, PooledHandleCap? replicaCap = null, TimeSpan? lifetime = null)
    {
        var handleId = Guid.NewGuid();
        Open(binding, handleId, resource, closeWhenIdle, cap, replicaCap, lifetime);
        return handleId;
    }

    public void Open(PooledBinding binding, Guid handleId, IAsyncDisposable resource, bool closeWhenIdle, PooledHandleCap? cap = null, PooledHandleCap? replicaCap = null, TimeSpan? lifetime = null)
    {
        var entry = new Entry(binding, handleId, resource);
        Exception? refusal = null;
        lock (gate)
        {
            refusal = AdmitLocked(binding, handleId, entry, resource, closeWhenIdle, cap, replicaCap, lifetime);
        }

        if (refusal is not null)
        {
            StartDisposal(entry);
            throw refusal;
        }
    }

    private PoolCallException? AdmitLocked(
        PooledBinding binding, Guid handleId, Entry entry, IAsyncDisposable resource, bool closeWhenIdle,
        PooledHandleCap? cap, PooledHandleCap? replicaCap, TimeSpan? lifetime)
    {
        if (disposed || unbound.TryGetValue(binding, out _))
        {
            return new PoolCallException(PluginCallCodes.InstanceUnknown, "The binding is no longer bound to this pool replica.");
        }

        if (!table.TryGetValue(binding, out var handles))
        {
            handles = [];
            table[binding] = handles;
        }

        if (handles.Count >= PooledHandleLimits.MaxPerInstance)
        {
            return HostLimitRefusal.Reached(HostLimitResources.Handles, PooledHandleLimits.MaxPerInstance);
        }

        if (cap is not null && handles.Values.Count(held => held.Resource.GetType() == resource.GetType()) >= cap.Max)
        {
            return HostLimitRefusal.Reached(cap.Resource, cap.Max);
        }

        if (replicaCap is not null && CountInReplica(binding.ReplicaId, resource.GetType()) >= replicaCap.Max)
        {
            return HostLimitRefusal.Reached(replicaCap.Resource, replicaCap.Max);
        }

        if (handles.ContainsKey(handleId))
        {
            return new PoolCallException(HostFaultCodes.ArgumentInvalid, "The binding already holds a handle with that id.");
        }

        handles[handleId] = entry;
        if (closeWhenIdle)
        {
            entry.LastActivity = timeProvider.GetTimestamp();
            entry.Timer = timeProvider.CreateTimer(unused => { _ = CloseIdleAsync(entry); }, null, PooledHandleLimits.IdleTimeout, Timeout.InfiniteTimeSpan);
        }

        if (lifetime is { } span)
        {
            entry.Lifetime = span;
            entry.LifetimeTimer = timeProvider.CreateTimer(unused => { _ = CloseExpiredAsync(entry); }, null, span, Timeout.InfiniteTimeSpan);
        }

        return null;
    }

    public PooledHandleUse<T> Use<T>(PooledBinding binding, Guid handleId)
        where T : class
    {
        Entry entry;
        lock (gate)
        {
            if (!table.TryGetValue(binding, out var handles)
                || !handles.TryGetValue(handleId, out entry!)
                || entry.Resource is not T)
            {
                throw new PoolCallException(HandleCodes.Unknown, "The binding holds no such handle.");
            }

            if (entry.InUse)
            {
                throw new PoolCallException(HandleCodes.Busy, "The handle is in use by another call.");
            }

            entry.InUse = true;
        }

        return new PooledHandleUse<T>((T)entry.Resource, () => EndUse(entry));
    }

    public async ValueTask CloseAsync(PooledBinding binding, Guid handleId)
    {
        Entry? entry = null;
        var disposeNow = false;
        lock (gate)
        {
            if (table.TryGetValue(binding, out var handles) && handles.Remove(handleId, out entry))
            {
                disposeNow = Detach(entry);
                if (handles.Count == 0)
                {
                    table.Remove(binding);
                }
            }
        }

        if (disposeNow)
        {
            await DisposeEntryAsync(entry!).ConfigureAwait(false);
        }
        else if (entry is not null)
        {
            AbortInUse(entry);
        }
    }

    public int Count<T>(PooledBinding binding)
        where T : class
    {
        lock (gate)
        {
            return table.TryGetValue(binding, out var handles) ? handles.Values.Count(entry => entry.Resource is T) : 0;
        }
    }

    public bool IsInUse(PooledBinding binding, Guid handleId)
    {
        lock (gate)
        {
            return table.TryGetValue(binding, out var handles) && handles.TryGetValue(handleId, out var entry) && entry.InUse;
        }
    }

    public void Unbound(PooledBinding binding)
    {
        var (toDispose, toAbort) = DetachAll(binding);
        foreach (var entry in toDispose)
        {
            ReleaseNow(entry);
            StartDisposal(entry);
        }

        foreach (var entry in toAbort)
        {
            AbortInUse(entry);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var (toDispose, toAbort) = DetachEverything();
        foreach (var entry in toAbort)
        {
            AbortInUse(entry);
        }

        await Task.WhenAll(toDispose.Select(DisposeEntryAsync)).ConfigureAwait(false);
    }

    public void Dispose()
    {
        var (toDispose, toAbort) = DetachEverything();
        foreach (var entry in toDispose)
        {
            ReleaseNow(entry);
            StartDisposal(entry);
        }

        foreach (var entry in toAbort)
        {
            AbortInUse(entry);
        }
    }

    public bool Holds<T>(PoolReplicaId replicaId)
        where T : class
    {
        lock (gate)
        {
            return table.Any(pair => pair.Key.ReplicaId == replicaId && pair.Value.Values.Any(held => held.Resource is T));
        }
    }

    private int CountInReplica(PoolReplicaId replicaId, Type resourceType) =>
        table.Where(pair => pair.Key.ReplicaId == replicaId)
            .Sum(pair => pair.Value.Values.Count(held => held.Resource.GetType() == resourceType))
        + closing.Count(held => held.Binding.ReplicaId == replicaId && held.Resource.GetType() == resourceType);

    private (List<Entry> ToDispose, List<Entry> ToAbort) DetachEverything()
    {
        List<Entry> toDispose = [];
        List<Entry> toAbort = [];
        lock (gate)
        {
            disposed = true;
            foreach (var handles in table.Values)
            {
                foreach (var entry in handles.Values)
                {
                    if (Detach(entry))
                    {
                        toDispose.Add(entry);
                    }
                    else
                    {
                        toAbort.Add(entry);
                    }
                }
            }

            table.Clear();
        }

        return (toDispose, toAbort);
    }

    private (List<Entry> ToDispose, List<Entry> ToAbort) DetachAll(PooledBinding binding)
    {
        List<Entry> toDispose = [];
        List<Entry> toAbort = [];
        lock (gate)
        {
            unbound.AddOrUpdate(binding, binding);
            if (table.Remove(binding, out var handles))
            {
                foreach (var entry in handles.Values)
                {
                    if (Detach(entry))
                    {
                        toDispose.Add(entry);
                    }
                    else
                    {
                        toAbort.Add(entry);
                    }
                }
            }
        }

        return (toDispose, toAbort);
    }

    private void AbortInUse(Entry entry)
    {
        if (entry.Resource is not IPooledHandleAbort abortable)
        {
            return;
        }

        try
        {
            abortable.Abort();
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, entry.Binding.SubjectId, entry.HandleId);
        }
    }

    private void ReleaseNow(Entry entry)
    {
        if (entry.Resource is not IPooledHandleRelease releasable)
        {
            return;
        }

        try
        {
            releasable.ReleaseNow();
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, entry.Binding.SubjectId, entry.HandleId);
        }
    }

    private bool Detach(Entry entry)
    {
        entry.Removed = true;
        closing.Add(entry);
        entry.Timer?.Dispose();
        entry.LifetimeTimer?.Dispose();
        return !entry.InUse;
    }

    private void EndUse(Entry entry)
    {
        var disposeNow = false;
        lock (gate)
        {
            entry.InUse = false;
            if (entry.Removed)
            {
                disposeNow = true;
            }
            else if (entry.Timer is not null)
            {
                entry.LastActivity = timeProvider.GetTimestamp();
                entry.Timer.Change(PooledHandleLimits.IdleTimeout, Timeout.InfiniteTimeSpan);
            }
        }

        if (disposeNow)
        {
            StartDisposal(entry);
        }
    }

    private async Task CloseIdleAsync(Entry entry)
    {
        lock (gate)
        {
            if (entry.Removed || entry.InUse)
            {
                return;
            }

            var remaining = PooledHandleLimits.IdleTimeout - timeProvider.GetElapsedTime(entry.LastActivity);
            if (remaining > TimeSpan.Zero)
            {
                entry.Timer!.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }

            if (!table.TryGetValue(entry.Binding, out var handles) || !handles.Remove(entry.HandleId))
            {
                return;
            }

            if (handles.Count == 0)
            {
                table.Remove(entry.Binding);
            }

            Detach(entry);
        }

        LogClosedIdle(logger, entry.Binding.SubjectId, entry.HandleId, PooledHandleLimits.IdleTimeout);
        await DisposeEntryAsync(entry).ConfigureAwait(false);
    }

    private async Task CloseExpiredAsync(Entry entry)
    {
        bool disposeNow;
        lock (gate)
        {
            if (entry.Removed || !table.TryGetValue(entry.Binding, out var handles) || !handles.Remove(entry.HandleId))
            {
                return;
            }

            if (handles.Count == 0)
            {
                table.Remove(entry.Binding);
            }

            disposeNow = Detach(entry);
        }

        LogClosedAtLifetime(logger, entry.Binding.SubjectId, entry.HandleId, entry.Lifetime);
        if (disposeNow)
        {
            await DisposeEntryAsync(entry).ConfigureAwait(false);
        }
        else
        {
            AbortInUse(entry);
        }
    }

    private void StartDisposal(Entry entry) => _ = Task.Run(() => DisposeEntryAsync(entry));

    private async Task DisposeEntryAsync(Entry entry)
    {
        try
        {
            await entry.Resource.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, entry.Binding.SubjectId, entry.HandleId);
        }
        finally
        {
            lock (gate)
            {
                closing.Remove(entry);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The handle {HandleId:N} of the binding subject {SubjectId:N} was closed after {IdleTimeout} without use.")]
    private static partial void LogClosedIdle(ILogger logger, Guid subjectId, Guid handleId, TimeSpan idleTimeout);

    [LoggerMessage(Level = LogLevel.Information, Message = "The handle {HandleId:N} of the binding subject {SubjectId:N} was closed at its lifetime of {Lifetime}.")]
    private static partial void LogClosedAtLifetime(ILogger logger, Guid subjectId, Guid handleId, TimeSpan lifetime);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A handle {HandleId:N} of the binding subject {SubjectId:N} failed to close.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid subjectId, Guid handleId);

    private sealed class Entry(PooledBinding binding, Guid handleId, IAsyncDisposable resource)
    {
        public PooledBinding Binding { get; } = binding;

        public Guid HandleId { get; } = handleId;

        public IAsyncDisposable Resource { get; } = resource;

        public ITimer? Timer { get; set; }

        public ITimer? LifetimeTimer { get; set; }

        public TimeSpan Lifetime { get; set; }

        public long LastActivity { get; set; }

        public bool InUse { get; set; }

        public bool Removed { get; set; }
    }
}
