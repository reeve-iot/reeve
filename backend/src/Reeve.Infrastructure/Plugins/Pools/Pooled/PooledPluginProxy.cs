using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal abstract class PooledPluginProxy(IPooledInstance owner) : IReevePlugin
{
    protected IPooledInstance Owner { get; } = owner;

    public Task StartAsync(CancellationToken cancellationToken) => Owner.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Owner.StopAsync(cancellationToken);

    public PluginHealthReport GetHealth() => Owner.GetHealth();

    public ValueTask DisposeAsync() => Owner.DisposeAsync();
}
