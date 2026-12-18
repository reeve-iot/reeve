using System.Collections.Concurrent;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Envelope;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal sealed class PooledViewerSeat(PooledBinding binding, string? homeHint, Action release) : IDisposable
{
    private int released;

    public PooledBinding Binding { get; } = binding;

    public string? HomeHint { get; } = homeHint;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
        {
            release();
        }
    }
}

internal abstract record ViewerSeat
{
    private ViewerSeat()
    {
    }

    public sealed record Granted(PooledViewerSeat Seat) : ViewerSeat;

    public sealed record Full : ViewerSeat;

    public sealed record NotRunning : ViewerSeat;
}

internal interface IPooledViewerSeats
{
    ViewerSeat Take();
}

internal sealed class SeatLimit(int max)
{
    private int taken;

    public bool TryTake()
    {
        if (Interlocked.Increment(ref taken) <= max)
        {
            return true;
        }

        Interlocked.Decrement(ref taken);
        return false;
    }

    public void Return() => Interlocked.Decrement(ref taken);
}

internal sealed class InstanceViewerSeats(Func<PooledBinding?> current, int max) : IPooledViewerSeats
{
    private readonly SeatLimit limit = new(max);

    public ViewerSeat Take() => current() switch
    {
        { } binding when !binding.Ended.IsCancellationRequested => limit.TryTake()
            ? new ViewerSeat.Granted(new PooledViewerSeat(binding, null, limit.Return))
            : new ViewerSeat.Full(),
        _ => new ViewerSeat.NotRunning(),
    };
}

internal sealed class ViewerHomes(IReplicaIdentity replica, Func<string, bool> registered)
{
    public string ReplicaId => replica.ReplicaId;

    public bool IsRegistered(string poolId) => registered(poolId);
}

internal sealed class GrainViewerSeats(
    PooledBindings bindings, string pluginTypeId, Guid instanceId, string poolId, ViewerHomes homes, int max) : IPooledViewerSeats, IDisposable
{
    private readonly SeatLimit limit = new(max);
    private readonly PoolReplicaId observer = PoolHostObservers.IdOf(homes.ReplicaId, poolId);
    private readonly ConcurrentDictionary<Guid, PooledBinding> live = new();
    private int retired;

    public ViewerSeat Take()
    {
        if (Volatile.Read(ref retired) != 0 || !homes.IsRegistered(poolId))
        {
            return new ViewerSeat.NotRunning();
        }

        if (!limit.TryTake())
        {
            return new ViewerSeat.Full();
        }

        var binding = new PooledBinding(PooledBindingKind.Viewer, pluginTypeId, instanceId, observer, DenyAllHostServices.Instance);
        live[binding.BindingId] = binding;
        bindings.Bind(binding);
        return new ViewerSeat.Granted(new PooledViewerSeat(binding, homes.ReplicaId, () =>
        {
            live.TryRemove(binding.BindingId, out _);
            bindings.Unbind(binding);
            limit.Return();
        }));
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref retired, 1);
        foreach (var binding in live.Values)
        {
            bindings.Unbind(binding);
        }
    }
}
