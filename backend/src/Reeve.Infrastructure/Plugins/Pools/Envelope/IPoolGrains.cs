using System.Security.Cryptography;
using System.Text;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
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
    public async Task<CallResult> OpenAsync(string key, ScopeOpen open)
    {
        var scope = grains.GetGrain<ITypeScopeGrain>(key);
        if (open.Kind is not ScopeKind.Flow)
        {
            return await scope.Open(open).ConfigureAwait(false);
        }

        var active = await grains.GetGrain<IManagementGrain>(0).GetHosts(onlyActive: true).ConfigureAwait(false);
        RequestContext.Set(IPlacementDirector.PlacementHintKey, ReplicaOfFlow(open.Subject, active.Keys)!);
        try
        {
            return await scope.Open(open).ConfigureAwait(false);
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    public Task CloseAsync(string key, Guid binding) => grains.GetGrain<ITypeScopeGrain>(key).Close(binding);

    public Task<bool> IsOpenAsync(string key, Guid binding) => grains.GetGrain<ITypeScopeGrain>(key).IsOpen(binding);

    private static SiloAddress? ReplicaOfFlow(Guid subjectId, IEnumerable<SiloAddress> active) =>
        active.MaxBy(
            replica => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{subjectId:N}@{replica.ToParsableString()}"))),
            StringComparer.Ordinal);
}
