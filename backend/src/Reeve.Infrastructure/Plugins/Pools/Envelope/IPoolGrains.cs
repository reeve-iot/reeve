using Orleans;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal interface IPoolGrains
{
    Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken);

    Task FeedAsync(Guid instanceId, FeedDelivery delivery);

    Task<CallResult> DescribeAsync(string poolId, TypeDescribe request);
}

internal sealed class ClusterClientGrains(IGrainFactory grains) : IPoolGrains
{
    public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken) => route switch
    {
        PoolCallRoute.Instance instance => grains.GetGrain<IPluginInstanceGrain>(instance.InstanceId).Call(call, cancellationToken),
        PoolCallRoute.Scope scope => grains.GetGrain<ITypeScopeGrain>(scope.Key).Call(call, cancellationToken),
        _ => throw new InvalidOperationException($"The call route {route.GetType().Name} is not a known case."),
    };

    public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => grains.GetGrain<IPluginInstanceGrain>(instanceId).Feed(delivery);

    public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => grains.GetGrain<IPoolSupervisorGrain>(poolId).Describe(request);
}

internal interface IPoolScopeGrains
{
    Task<CallResult> OpenAsync(string key, ScopeOpen open);

    Task CloseAsync(string key, Guid binding);

    Task<bool> IsOpenAsync(string key, Guid binding);
}

internal sealed class ClusterClientScopeGrains(IGrainFactory grains) : IPoolScopeGrains
{
    public Task<CallResult> OpenAsync(string key, ScopeOpen open) => grains.GetGrain<ITypeScopeGrain>(key).Open(open);

    public Task CloseAsync(string key, Guid binding) => grains.GetGrain<ITypeScopeGrain>(key).Close(binding);

    public Task<bool> IsOpenAsync(string key, Guid binding) => grains.GetGrain<ITypeScopeGrain>(key).IsOpen(binding);
}
