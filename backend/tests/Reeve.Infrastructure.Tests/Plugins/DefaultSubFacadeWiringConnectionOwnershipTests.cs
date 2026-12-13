using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DefaultSubFacadeWiringConnectionOwnershipTests
{
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000c2");
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000cf");


    private static PluginHostServicesContext Ctx() =>
        new(PluginHostServicesFlow.SteadyState, Instance, true, RepositoryId: Guid.NewGuid(), PluginTypeId: "p.type",
            Requested: PluginManifestPermissions.Empty, SystemUserId: SystemUser, Logger: NullLogger.Instance);

    private static DefaultSubFacadeWiring Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var sp = services.BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var ssrfGuard = new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        return new DefaultSubFacadeWiring(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            ssrfGuard,
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
    }

    [Fact]
    public void Connection_ownership_is_present_even_with_zero_granted_permissions()
    {
        var wiring = Build();

        var bag = wiring.Wire(
            Array.Empty<string>(), PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag.Should().ContainKey(typeof(IPluginConnectionOwnership),
            "the single-owner coordination primitive is baseline (always present), not permission-gated");
        ((IPluginConnectionOwnership)bag[typeof(IPluginConnectionOwnership)]).IsMultiReplica
            .Should().BeTrue("a plugin's connection lease goes through the cluster at every replica count");
    }
}
