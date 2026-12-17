namespace Reeve.PluginHost;

internal sealed class PoolReadiness(PoolReadyMarker? marker, bool awaitsSilo)
{
    private readonly Lock gate = new();
    private bool sessionUp;
    private bool siloUp;
    private IDisposable? raised;

    public IDisposable SessionConnected() => Mark(up => sessionUp = up);

    public IDisposable SiloActive() => Mark(up => siloUp = up);

    private Part Mark(Action<bool> set)
    {
        lock (gate)
        {
            set(true);
            Reconcile();
        }

        return new Part(this, set);
    }

    private void Unmark(Action<bool> set)
    {
        lock (gate)
        {
            set(false);
            Reconcile();
        }
    }

    private void Reconcile()
    {
        var ready = sessionUp && (siloUp || !awaitsSilo);
        switch (ready, raised)
        {
            case (true, null):
                raised = marker?.Raise();
                break;
            case (false, not null):
                raised.Dispose();
                raised = null;
                break;
        }
    }

    private sealed class Part(PoolReadiness readiness, Action<bool> set) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                readiness.Unmark(set);
            }
        }
    }
}
