namespace Reeve.PluginHost;

internal sealed class PoolReadiness
{
    private int active;

    public bool IsActive => Volatile.Read(ref active) > 0;

    public IDisposable SiloActive()
    {
        Interlocked.Increment(ref active);
        return new Active(this);
    }

    private sealed class Active(PoolReadiness readiness) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.Decrement(ref readiness.active);
            }
        }
    }
}
