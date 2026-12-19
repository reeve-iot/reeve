using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record PooledFeedTarget(Guid InstanceId, string PoolId, DeviceFeeds Feeds, PluginDeviceTypeScope Scope);
