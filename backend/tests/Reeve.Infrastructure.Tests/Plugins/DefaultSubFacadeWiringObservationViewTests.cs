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
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DefaultSubFacadeWiringObservationViewTests
{
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000cf");

    private readonly IWorkloadInstanceRepository _workloads = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadSessionRegistry _sessions = Substitute.For<IWorkloadSessionRegistry>();

    [Fact]
    public async Task Workloads_command_grants_a_view_of_the_calling_plugins_own_workloads_beside_the_command_sender()
    {
        var own = WorkloadInstance.Create(Guid.NewGuid(), Instance, "p.type", "bridge", DateTimeOffset.UnixEpoch);
        _workloads.ListByPluginInstanceAsync(Instance, Arg.Any<CancellationToken>()).Returns([own]);
        _sessions.LocateAsync(default, default).ReturnsForAnyArgs(new AdapterSessionLocation.Here());

        var bag = Build().Wire([PluginPermissions.WorkloadsCommand], PluginDeviceTypeScope.AllTypes,
            PluginEgressScope.DenyAll, Ctx());

        bag.Should().ContainKey(typeof(IWorkloadCommandSender), "the view shares the code that grants the sender");
        var view = bag[typeof(IWorkloadObservationView)].Should().BeAssignableTo<IWorkloadObservationView>().Which;
        (await view.GetFreshnessAsync(own.Id)).Availability.Should().Be(ObservationAvailability.Local);
        (await view.GetFreshnessAsync(Guid.NewGuid())).Availability.Should().Be(ObservationAvailability.Unavailable);
    }

    [Theory]
    [InlineData(PluginPermissions.DevicesRead)]
    [InlineData(PluginPermissions.DevicesControl)]
    [InlineData(PluginPermissions.Cache)]
    public void No_other_permission_code_grants_the_observation_view(string code)
    {
        var bag = Build().Wire([code], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag.Should().NotContainKey(typeof(IWorkloadObservationView));
    }

    [Fact]
    public void A_plugin_with_no_permissions_at_all_is_handed_no_observation_view()
    {
        var bag = Build().Wire([], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag.Should().NotContainKey(typeof(IWorkloadObservationView));
    }

    private static PluginHostServicesContext Ctx() =>
        new(PluginHostServicesFlow.SteadyState, Instance, true, RepositoryId: Guid.NewGuid(), PluginTypeId: "p.type",
            Requested: PluginManifestPermissions.Empty, SystemUserId: SystemUser, Logger: NullLogger.Instance);

    private DefaultSubFacadeWiring Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        services.AddScoped(_ => _workloads);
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
            _sessions,
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()));
    }
}
