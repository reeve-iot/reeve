using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Tests.Shared;

internal static class InertPooledFactories
{
    public static PooledPluginFactories Create()
    {
        var replicas = Substitute.For<IPoolReplicas>();
        return new PooledPluginFactories(
            InertTypeVerification.Instance,
            new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance),
            InertFileOffers.Instance,
            replicas,
            new FixedPoolAssignments(),
            new PoolCalls(() => replicas),
            new PooledBindings(),
            TimeProvider.System,
            null!,
            NullLoggerFactory.Instance,
            Options.Create(new PluginsOptions()),
            new PooledCallBudgets(Options.Create(new DeviceOnboardingServiceOptions()), Options.Create(new WorkloadObservationReplicationOptions())),
            new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.ViewerHomes(new Reeve.Infrastructure.Cluster.ReplicaIdentity("test-replica"), _ => true));
    }
}
