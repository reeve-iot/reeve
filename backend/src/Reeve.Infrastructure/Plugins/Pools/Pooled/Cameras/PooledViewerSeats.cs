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

internal sealed class GrainViewerSeats(
    PooledBindings bindings, string pluginTypeId, Guid instanceId, PoolReplicaId observer, string homeReplicaId, int max) : IPooledViewerSeats
{
    private readonly SeatLimit limit = new(max);

    public ViewerSeat Take()
    {
        if (!limit.TryTake())
        {
            return new ViewerSeat.Full();
        }

        var binding = new PooledBinding(PooledBindingKind.Viewer, pluginTypeId, instanceId, observer, DenyAllHostServices.Instance);
        bindings.Bind(binding);
        return new ViewerSeat.Granted(new PooledViewerSeat(binding, homeReplicaId, () =>
        {
            bindings.Unbind(binding);
            limit.Return();
        }));
    }
}
