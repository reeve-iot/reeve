namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstallGate
{
    ValueTask<IDisposable> EnterAsync(string pluginTypeId, CancellationToken cancellationToken);

    ValueTask<IDisposable?> TryEnterSweepAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class PluginInstallInFlight : IPluginInstallGate
{
    private readonly System.Threading.Lock statesLock = new();
    private readonly Dictionary<string, GateState> states = new(StringComparer.OrdinalIgnoreCase);

    internal int TrackedTypeCount
    {
        get
        {
            lock (statesLock)
                return states.Count;
        }
    }

    public async ValueTask<IDisposable> EnterAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var (key, state) = AcquireState(pluginTypeId);
        try
        {
            await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref state.ActiveInstalls);
            state.Gate.Release();
            return new InstallLease(this, key, state);
        }
        catch
        {
            ReleaseState(key, state);
            throw;
        }
    }

    public async ValueTask<IDisposable?> TryEnterSweepAsync(
        string pluginTypeId, CancellationToken cancellationToken)
    {
        var (key, state) = AcquireState(pluginTypeId);
        try
        {
            await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref state.ActiveInstalls) > 0)
            {
                state.Gate.Release();
                ReleaseState(key, state);
                return null;
            }

            return new SweepLease(this, key, state);
        }
        catch
        {
            ReleaseState(key, state);
            throw;
        }
    }

    private static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    private (string Key, GateState State) AcquireState(string pluginTypeId)
    {
        var key = Fold(pluginTypeId);
        lock (statesLock)
        {
            if (!states.TryGetValue(key, out var state))
            {
                state = new GateState();
                states.Add(key, state);
            }
            state.References++;
            return (key, state);
        }
    }

    private void ReleaseState(string key, GateState state)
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
        public int ActiveInstalls;
        public int References;
    }

    private sealed class InstallLease(PluginInstallInFlight owner, string key, GateState state) : IDisposable
    {
        private GateState? active = state;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref active, null);
            if (current is null)
                return;

            Interlocked.Decrement(ref current.ActiveInstalls);
            owner.ReleaseState(key, current);
        }
    }

    private sealed class SweepLease(PluginInstallInFlight owner, string key, GateState state) : IDisposable
    {
        private GateState? held = state;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref held, null);
            if (current is null)
                return;
            current.Gate.Release();
            owner.ReleaseState(key, current);
        }
    }
}
