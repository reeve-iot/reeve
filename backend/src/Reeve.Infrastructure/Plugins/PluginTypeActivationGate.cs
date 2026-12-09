namespace Reeve.Infrastructure.Plugins;

public sealed class PluginTypeActivationGate
{
    private readonly System.Threading.Lock statesLock = new();
    private readonly Dictionary<string, GateState> states = new(StringComparer.Ordinal);

    internal int TrackedTypeCount
    {
        get
        {
            lock (statesLock)
                return states.Count;
        }
    }

    internal int EntrantsFor(string pluginTypeId)
    {
        lock (statesLock)
            return states.TryGetValue(pluginTypeId.Trim().ToLowerInvariant(), out var state) ? state.References : 0;
    }

    public async ValueTask<IDisposable> EnterAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pluginTypeId);
        var key = pluginTypeId.Trim().ToLowerInvariant();
        var state = Acquire(key);
        try
        {
            await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release(key, state);
            throw;
        }

        return new Lease(this, key, state);
    }

    private GateState Acquire(string key)
    {
        lock (statesLock)
        {
            if (!states.TryGetValue(key, out var state))
            {
                state = new GateState();
                states.Add(key, state);
            }
            state.References++;
            return state;
        }
    }

    private void Release(string key, GateState state)
    {
        lock (statesLock)
        {
            if (--state.References == 0 && states.TryGetValue(key, out var current) && ReferenceEquals(current, state))
                states.Remove(key);
        }
    }

    private sealed class GateState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int References;
    }

    private sealed class Lease(PluginTypeActivationGate owner, string key, GateState state) : IDisposable
    {
        private GateState? held = state;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref held, null);
            if (current is null)
                return;

            current.Gate.Release();
            owner.Release(key, current);
        }
    }
}
