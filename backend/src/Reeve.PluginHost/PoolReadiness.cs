namespace Reeve.PluginHost;

internal sealed class PoolReadiness(PoolReadyMarker? marker)
{
    private readonly Lock gate = new();
    private IDisposable? raised;

    public IDisposable SiloActive()
    {
        lock (gate)
        {
            raised ??= marker?.Raise();
        }

        return new Active(this);
    }

    private void Lower()
    {
        lock (gate)
        {
            raised?.Dispose();
            raised = null;
        }
    }

    private sealed class Active(PoolReadiness readiness) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                readiness.Lower();
            }
        }
    }
}
