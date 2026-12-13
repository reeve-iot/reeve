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
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DefaultSubFacadeWiringOutputLocatorTests
{
    private static readonly IOutputPlugin First = Substitute.For<IOutputPlugin>();
    private static readonly IOutputPlugin Second = Substitute.For<IOutputPlugin>();
    private static readonly Guid FirstInstance = Guid.NewGuid();
    private static readonly Guid SecondInstance = Guid.NewGuid();

    [Theory]
    [InlineData("first.type")]
    [InlineData("second.type")]
    public void A_facade_locates_only_the_output_instances_of_the_plugin_type_it_was_built_for(string pluginTypeId)
    {
        var running = Substitute.For<IOutputPluginsByType>();
        running.GetOutputPluginsOf(Arg.Any<string>()).Returns(call => call.Arg<string>() switch
        {
            "first.type" => [(FirstInstance, First)],
            "second.type" => [(SecondInstance, Second)],
            _ => [],
        });

        var bag = Build(running).Wire([], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx(pluginTypeId));

        var expected = pluginTypeId == "first.type" ? FirstInstance : SecondInstance;
        ((IOutputPluginLocator)bag[typeof(IOutputPluginLocator)]).GetOutputPlugins().Select(p => p.InstanceId)
            .Should().Equal(expected);
    }

    private static PluginHostServicesContext Ctx(string pluginTypeId) =>
        new(PluginHostServicesFlow.SteadyState, Guid.NewGuid(), true, RepositoryId: Guid.NewGuid(), PluginTypeId: pluginTypeId,
            Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance);

    internal static DefaultSubFacadeWiring Build(IOutputPluginsByType running)
    {
        var services = new ServiceCollection();
        services.AddSingleton(running);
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
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
    }
}
