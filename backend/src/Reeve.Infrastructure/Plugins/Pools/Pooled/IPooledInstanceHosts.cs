using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPooledInstanceHosts
{
    ValueTask<PooledInstanceHost> GetAsync(Guid instanceId, string? askingPoolId, CancellationToken cancellationToken);
}

internal sealed record PooledInstanceHost(PooledBinding Binding, IDeviceEventSink DeviceEvents);
