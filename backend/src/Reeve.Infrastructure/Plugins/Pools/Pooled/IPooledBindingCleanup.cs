namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPooledBindingCleanup
{
    void Unbound(PooledBinding binding);
}
