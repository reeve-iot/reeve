using System;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DefaultSubFacadeWiringMqttOutboundTests
{
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000cf");

    private static PluginHostServicesContext Ctx() =>
        new(PluginHostServicesFlow.SteadyState, Instance, RepositoryId: Guid.NewGuid(), PluginTypeId: "p.type",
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
            Substitute.For<IReplicaIdentity>(),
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
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()));
    }

    private static Func<MqttConnectionOptions, IMqttConnection> Facade(PluginHostScope hosts)
    {
        var bag = Build().Wire([PluginPermissions.MqttOutbound], PluginDeviceTypeScope.AllTypes, PluginEgressScope.FromGrant(hosts), Ctx());
        return ((IMqttEgress)bag[typeof(IMqttEgress)]).CreateMqttConnection;
    }

    private static MqttConnectionOptions Broker(string? host, int? port = 8883)
        => new(Role: "camera-events", Host: host, Port: port, Username: "theirs", Password: "theirs");

    [Fact]
    public void mqtt_outbound_refuses_a_request_that_names_no_broker()
    {
        var facade = Facade(PluginHostScope.FromTokens(["*"]));

        var connect = () => facade(Broker(host: null));

        connect.Should().Throw<PluginEgressNotAllowedException>()
            .WithMessage("*broker*", "a broker the plugin does not name is refused, since Reeve has none of its own");
    }

    [Fact]
    public void mqtt_outbound_connects_to_a_broker_the_plugin_names_and_the_grant_admits()
    {
        var facade = Facade(PluginHostScope.FromTokens(["broker.example.test"]));

        facade(Broker("broker.example.test")).Should().NotBeNull();
    }

    [Fact]
    public void mqtt_outbound_refuses_a_broker_outside_the_granted_hosts()
    {
        var facade = Facade(PluginHostScope.FromTokens(["broker.example.test"]));

        var connect = () => facade(Broker("elsewhere.example.test"));

        connect.Should().Throw<PluginEgressNotAllowedException>();
    }

    [Theory]
    [InlineData("broker.example.test:1883", true)]
    [InlineData("broker.example.test:8884", false)]
    public void mqtt_outbound_judges_a_broker_named_without_a_port_on_the_port_it_will_dial(string grant, bool admitted)
    {
        var facade = Facade(PluginHostScope.FromTokens([grant]));

        var connect = () => facade(Broker("broker.example.test", port: null));

        if (admitted)
            connect.Should().NotThrow();
        else
            connect.Should().Throw<PluginEgressNotAllowedException>();
    }

    [Fact]
    public void mqtt_outbound_refuses_every_broker_when_no_host_was_granted()
    {
        var facade = Facade(PluginHostScope.DenyAll);

        var connect = () => facade(Broker("broker.example.test"));

        connect.Should().Throw<PluginEgressNotAllowedException>("the host axis fails closed, as it does for HTTP");
    }

    [Fact]
    public void mqtt_outbound_refuses_Reeves_own_broker_named_explicitly_when_it_is_not_granted()
    {
        var facade = Facade(PluginHostScope.FromTokens(["broker.example.test"]));

        var connect = () => facade(Broker("reeve-mosquitto", port: 1883));

        connect.Should().Throw<PluginEgressNotAllowedException>();
    }
}
