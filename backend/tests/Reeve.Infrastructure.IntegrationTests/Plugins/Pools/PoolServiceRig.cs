using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

internal static class PoolServiceRig
{
    public static PluginPoolService Create(ReeveDbContext db, ISystemClock clock, PluginRegistry? registry = null)
    {
        var directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        return new PluginPoolService(
            db, Substitute.For<IAuthorizationService>(), clock, registry ?? EmptyRegistry(),
            directory, Substitute.For<IConfigView<PluginTypeState>>(), DeploymentCapabilities.All, directory,
            Substitute.For<IExternalPoolSessions>(), Substitute.For<IOwnershipCoordinationMode>(),
            Substitute.For<IPoolPlacements>(), Substitute.For<IFeatureConfig<PoolsConfig>>(), TestPoolLaunches.Child(), TestPoolLaunches.ChildFailures(),
            new ReplicaIdentity("replica-A"),
            () => Substitute.For<Reeve.Application.ReplicaStatus.IPoolHostTable>(),
            () => Substitute.For<IPoolHostRefusals>(),
            () => NoAssignmentForward.Instance,
            new FixedPartsPlacement());
    }

    public static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
}
