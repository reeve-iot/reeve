using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class PoolInstanceSlot(Guid instanceId, Action<PoolInstanceSlot> gone)
{
    private static readonly IReadOnlyList<LifecycleCall> NoCalls = [];

    private readonly object gate = new();
    private readonly List<LifecycleCall> calls = [];
    private readonly TaskCompletionSource creation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int shutdownClaimed;
    private bool disposeWanted;
    private SlotState state = SlotState.Creating;
    private PoolInstance? instance;
    private PoolHostServices? hostServices;

    internal enum SlotPresence
    {
        Present,
        Ending,
        Gone,
    }

    private enum SlotState
    {
        Creating,
        Live,
        Deferred,
        Disposing,
        Draining,
        Gone,
    }

    public Guid InstanceId => instanceId;

    public Task Creation => creation.Task;

    public Task Ended => ended.Task;

    public SlotPresence Presence
    {
        get
        {
            lock (gate)
            {
                return state switch
                {
                    SlotState.Gone => SlotPresence.Gone,
                    _ when disposeWanted => SlotPresence.Ending,
                    SlotState.Deferred or SlotState.Disposing or SlotState.Draining => SlotPresence.Ending,
                    _ => SlotPresence.Present,
                };
            }
        }
    }

    public void WantDispose()
    {
        lock (gate)
        {
            disposeWanted = true;
        }
    }

    public bool TryClaimShutdown() => Interlocked.Exchange(ref shutdownClaimed, 1) == 0;

    public void Publish(PoolInstance created, PoolHostServices? services = null)
    {
        lock (gate)
        {
            instance = created;
            hostServices = services;
            state = SlotState.Live;
            services?.Facades.MarkPublished();
        }

        creation.TrySetResult();
    }

    public void Abort()
    {
        lock (gate)
        {
            state = SlotState.Gone;
        }

        Finish();
        creation.TrySetResult();
    }

    public PoolInstance Live()
    {
        lock (gate)
        {
            return state == SlotState.Live ? instance! : throw Unknown();
        }
    }

    public PoolInstance? TryLive()
    {
        lock (gate)
        {
            return state == SlotState.Live ? instance : null;
        }
    }

    public PoolInstance? TryRunning() => TryLive() is { IsRunning: true } running ? running : null;

    public PoolHostServices? TryHostServices()
    {
        lock (gate)
        {
            return state == SlotState.Live ? hostServices : null;
        }
    }

    public PoolHostServices? TryHostServicesUnlessGone()
    {
        lock (gate)
        {
            return state == SlotState.Gone ? null : hostServices;
        }
    }

    public LifecycleCall BeginCall(LifecycleKind kind)
    {
        lock (gate)
        {
            if (state != SlotState.Live)
            {
                throw Unknown();
            }

            return Register(kind);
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

            if (calls.Count == 0)
            {
                state = SlotState.Disposing;
                return new DisposalTicket(instance!, Register(LifecycleKind.Dispose), NoCalls);
            }

            state = SlotState.Deferred;
            return new DisposalTicket(instance!, null, [.. calls]);
        }
    }

    public LifecycleCall ContinueDispose()
    {
        lock (gate)
        {
            state = SlotState.Disposing;
            return Register(LifecycleKind.Dispose);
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
            Finish();
        }
    }

    private LifecycleCall Register(LifecycleKind kind)
    {
        var call = new LifecycleCall(kind, CallEnded);
        calls.Add(call);
        return call;
    }

    private void CallEnded(LifecycleCall call)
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
            Finish();
        }
    }

    private void Finish()
    {
        gone(this);
        ended.TrySetResult();
    }

    private PoolCallException Unknown() =>
        new(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.");
}
