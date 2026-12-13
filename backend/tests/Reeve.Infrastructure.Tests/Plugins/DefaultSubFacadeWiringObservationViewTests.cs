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
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DefaultSubFacadeWiringObservationViewTests
{
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000cf");

    [Fact]
    public void Workloads_command_grants_the_observation_view_beside_the_command_sender()
    {
        var views = new RecordingViews();
        var wiring = Build(views);

        var bag = wiring.Wire([PluginPermissions.WorkloadsCommand], PluginDeviceTypeScope.AllTypes,
            PluginEgressScope.DenyAll, Ctx());

        bag.Should().ContainKey(typeof(IWorkloadObservationView));
        bag.Should().ContainKey(typeof(IWorkloadCommandSender), "the view shares the code that grants the sender");
        bag[typeof(IWorkloadObservationView)].Should().BeSameAs(views.Handed);
        views.Callers.Should().ContainSingle("the view is bound to the CALLING plugin instance")
            .Which.Should().Be(Instance);
    }

    [Theory]
    [InlineData(PluginPermissions.DevicesRead)]
    [InlineData(PluginPermissions.DevicesControl)]
    [InlineData(PluginPermissions.Cache)]
    public void No_other_permission_code_grants_the_observation_view(string code)
    {
        var views = new RecordingViews();
        var wiring = Build(views);

        var bag = wiring.Wire([code], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag.Should().NotContainKey(typeof(IWorkloadObservationView));
        views.Callers.Should().BeEmpty("a plugin without workloads.command is never handed a view");
    }

    [Fact]
    public void A_plugin_with_no_permissions_at_all_is_handed_no_observation_view()
    {
        var views = new RecordingViews();
        var wiring = Build(views);

        var bag = wiring.Wire([], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag.Should().NotContainKey(typeof(IWorkloadObservationView));
    }

    private static PluginHostServicesContext Ctx() =>
        new(PluginHostServicesFlow.SteadyState, Instance, true, RepositoryId: Guid.NewGuid(), PluginTypeId: "p.type",
            Requested: PluginManifestPermissions.Empty, SystemUserId: SystemUser, Logger: NullLogger.Instance);

    private static DefaultSubFacadeWiring Build(IWorkloadObservationViews views)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var sp = services.BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        return new DefaultSubFacadeWiring(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            views,
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
    }

    private sealed class RecordingViews : IWorkloadObservationViews
    {
        public List<Guid> Callers { get; } = [];

        public IWorkloadObservationView Handed { get; } = Substitute.For<IWorkloadObservationView>();

        public IWorkloadObservationView For(Guid pluginInstanceId)
        {
            Callers.Add(pluginInstanceId);
            return Handed;
        }
    }
}
