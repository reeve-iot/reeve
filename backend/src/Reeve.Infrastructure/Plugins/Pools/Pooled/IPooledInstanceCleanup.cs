namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPooledInstanceCleanup
{
    void Unbound(PooledBinding binding);
}
