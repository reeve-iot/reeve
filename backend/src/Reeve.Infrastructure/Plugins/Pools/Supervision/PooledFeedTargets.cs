namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record PooledFeedTarget(Guid InstanceId, string PoolId, string PluginTypeId);
