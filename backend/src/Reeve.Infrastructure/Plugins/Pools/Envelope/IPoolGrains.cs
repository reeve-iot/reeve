using Orleans;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal interface IPoolGrains
{
    Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken);
}

internal sealed class ClusterClientGrains(IGrainFactory grains) : IPoolGrains
{
    public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken) => route switch
    {
        PoolCallRoute.Instance instance => grains.GetGrain<IPluginInstanceGrain>(instance.InstanceId).Call(call, cancellationToken),
        PoolCallRoute.Scope scope => grains.GetGrain<ITypeScopeGrain>(scope.Key).Call(call, cancellationToken),
        _ => throw new InvalidOperationException($"The call route {route.GetType().Name} is not a known case."),
    };
}
