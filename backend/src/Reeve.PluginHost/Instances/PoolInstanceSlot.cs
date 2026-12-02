using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class PoolInstanceSlot(Guid instanceId, Action<PoolInstanceSlot> gone)
{
    private readonly object gate = new();
    private readonly List<LifecycleCall> calls = [];
    private readonly TaskCompletionSource creation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int shutdownClaimed;
    private SlotState state = SlotState.Creating;
    private PoolInstance? instance;

    private enum SlotState
    {
        Creating,
        Live,
        Disposing,
        Draining,
        Gone,
    }

    public Guid InstanceId => instanceId;

    public Task Creation => creation.Task;

    public bool IsDraining
    {
        get
        {
            lock (gate)
            {
                return state == SlotState.Draining;
            }
        }
    }

    public bool TryClaimShutdown() => Interlocked.Exchange(ref shutdownClaimed, 1) == 0;

    public void Publish(PoolInstance created)
    {
        lock (gate)
        {
            instance = created;
            state = SlotState.Live;
        }

        creation.TrySetResult();
    }

    public void Abort()
    {
        lock (gate)
        {
            state = SlotState.Gone;
        }

        gone(this);
        creation.TrySetResult();
    }

    public PoolInstance Live()
    {
        lock (gate)
        {
            return state == SlotState.Live ? instance! : throw Unknown();
        }
    }

    public LifecycleCall BeginCall()
    {
        lock (gate)
        {
            if (state != SlotState.Live)
            {
                throw Unknown();
            }

            return Register();
        }
    }

    public DisposalTicket? BeginDispose()
    {
        lock (gate)
        {
            if (state != SlotState.Live)
            {
                return null;
            }

            state = SlotState.Disposing;
            return new DisposalTicket(instance!, Register());
        }
    }

    public void Retire()
    {
        bool drained;
        lock (gate)
        {
            drained = calls.Count == 0;
            state = drained ? SlotState.Gone : SlotState.Draining;
        }

        if (drained)
        {
            gone(this);
        }
    }

    private LifecycleCall Register()
    {
        var call = new LifecycleCall(Ended);
        calls.Add(call);
        return call;
    }

    private void Ended(LifecycleCall call)
    {
        bool drained;
        lock (gate)
        {
            calls.Remove(call);
            drained = state == SlotState.Draining && calls.Count == 0;
            if (drained)
            {
                state = SlotState.Gone;
            }
        }

        if (drained)
        {
            gone(this);
        }
    }

    private PoolCallException Unknown() =>
        new(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.");
}
