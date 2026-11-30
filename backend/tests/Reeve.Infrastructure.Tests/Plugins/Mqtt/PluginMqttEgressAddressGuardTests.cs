using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class PluginMqttEgressAddressGuardTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private sealed class BlockSignal : ILogger<SsrfGuard>
    {
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && formatter(state, exception).Contains("Blocked egress", StringComparison.Ordinal))
                Blocked.TrySetResult();
        }
    }

    private static IMqttEgress Egress(
        Reeve.Infrastructure.Tests.Security.TestAllowlist allowlist, ILogger<SsrfGuard> guardLog, bool lanOnlyThroughOwnerAddresses = false,
        PluginEgressScope? grant = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-a");
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            replica,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, guardLog, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
                allowlistProvider: Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.FromOptions(allowlist)),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions { LanOnlyThroughOwnerAddresses = lanOnlyThroughOwnerAddresses }));
        var bag = wiring.Wire(
            [PluginPermissions.MqttOutbound], PluginDeviceTypeScope.AllTypes,
            grant ?? PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])),
            new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, Guid.NewGuid(), RepositoryId: Guid.NewGuid(),
                PluginTypeId: "p.type", Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(),
                Logger: NullLogger.Instance));
        return (IMqttEgress)bag[typeof(IMqttEgress)];
    }

    private const string LanBroker = "10.255.255.1";

    private static readonly PluginEgressScope FixedLanGrant =
        PluginEgressScope.FromGrant(PluginHostScope.FromTokens([LanBroker]));

    private static MqttConnectionOptions Broker(int port) => new(Role: "camera-events", Host: "127.0.0.1", Port: port);

    [Fact]
    public async Task A_plugin_mqtt_broker_on_loopback_is_refused_after_resolution()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var signal = new BlockSignal();
        try
        {
            var egress = Egress(new Reeve.Infrastructure.Tests.Security.TestAllowlist(), signal);
            await using var connection = egress.CreateMqttConnection(Broker(((IPEndPoint)listener.LocalEndpoint).Port));

            await connection.ConnectAsync(CancellationToken.None);

            await signal.Blocked.Task.WaitAsync(Bound);
            listener.Pending().Should().BeFalse("the guard refuses before a socket is opened");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task A_plugin_mqtt_broker_on_a_loopback_address_the_operator_lists_is_dialled()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var egress = Egress(new Reeve.Infrastructure.Tests.Security.TestAllowlist { AllowedAddresses = { IPAddress.Loopback } }, NullLogger<SsrfGuard>.Instance);
            await using var connection = egress.CreateMqttConnection(Broker(((IPEndPoint)listener.LocalEndpoint).Port));

            await connection.ConnectAsync(CancellationToken.None);

            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(Bound);
            accepted.Connected.Should().BeTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task A_lan_broker_the_owner_did_not_type_is_refused_under_the_lan_tightening()
    {
        var signal = new BlockSignal();
        var egress = Egress(new Reeve.Infrastructure.Tests.Security.TestAllowlist(), signal, lanOnlyThroughOwnerAddresses: true, grant: FixedLanGrant);
        await using var connection = egress.CreateMqttConnection(
            new MqttConnectionOptions(Role: "bridge", Host: LanBroker, Port: 1883));

        await connection.ConnectAsync(CancellationToken.None);

        await signal.Blocked.Task.WaitAsync(Bound);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void A_lan_broker_is_admitted_by_the_operators_private_host_list_or_without_the_lan_tightening(
        bool lanOnlyThroughOwnerAddresses, bool operatorListed, bool refused)
    {
        var options = new Reeve.Infrastructure.Tests.Security.TestAllowlist();
        if (operatorListed) options.AllowedPrivateHosts.Add(LanBroker);
        var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.FromOptions(options));

        guard.IsPluginConnectBlocked(
                new PluginConnectPolicy(FixedLanGrant, lanOnlyThroughOwnerAddresses), LanBroker, 1883, IPAddress.Parse(LanBroker))
            .Should().Be(refused);
    }
}
