using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DefaultSubFacadeWiringCoordinationModeTests
{
    private static readonly System.Guid Instance = System.Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly System.Guid SystemUser = System.Guid.Parse("00000000-0000-0000-0000-0000000000bf");

    private static PluginHostServicesContext Ctx() =>
        new(PluginHostServicesFlow.SteadyState, Instance, RepositoryId: System.Guid.NewGuid(), PluginTypeId: "p.type",
            Requested: PluginManifestPermissions.Empty, SystemUserId: SystemUser, Logger: NullLogger.Instance);

    private static DefaultSubFacadeWiring Build(IClusterMutexProvider mutexes)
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
            mutexes, Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()));
    }

    [Fact]
    public async Task A_connection_with_a_declared_status_topic_asks_the_mutex_for_its_leadership()
    {
        var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mutexes = Substitute.For<IClusterMutexProvider>();
        mutexes.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                asked.TrySetResult(call.Arg<string>());
                return Task.FromResult<IClusterMutex?>(null);
            });
        var bag = Build(mutexes).Wire(
            new[] { PluginPermissions.MqttOutbound }, PluginDeviceTypeScope.AllTypes,
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["127.0.0.1"])), Ctx());
        var mqtt = (IMqttEgress)bag[typeof(IMqttEgress)];

        await using var connection = mqtt.CreateMqttConnection(new MqttConnectionOptions(
            Role: "ha-mqtt-discovery",
            Will: new MqttWill("homeassistant/status", "offline", MqttReliability.AtLeastOnce, Retain: true),
            Birth: new MqttBirth("homeassistant/status", "online", MqttReliability.AtLeastOnce, Retain: true),
            Host: "127.0.0.1",
            Port: 1));
        await connection.ConnectAsync(CancellationToken.None);

        (await asked.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be("MqttStatus_127.0.0.1:1_homeassistant/status_Leader");
    }
}
