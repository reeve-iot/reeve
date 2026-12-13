using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DefaultSubFacadeWiringDeviceAxisTests
{
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000ff");

    private static PluginHostServicesContext Ctx() =>
        new(PluginHostServicesFlow.SteadyState, Instance, true, RepositoryId: Guid.NewGuid(), PluginTypeId: "p.type",
            Requested: PluginManifestPermissions.Empty, SystemUserId: SystemUser, Logger: NullLogger.Instance);

    private static (DefaultSubFacadeWiring Wiring, PluginDeviceOwnershipIndex Index) Build(IPluginInstanceManager? manager = null)
    {
        var index = new PluginDeviceOwnershipIndex();
        var services = new ServiceCollection();
        services.AddSingleton(manager ?? Substitute.For<IPluginInstanceManager>());
        services.AddSingleton(new DeviceIngestViewCache(
            (_, _) => Task.FromResult<DeviceIngestView?>(null),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(), Substitute.For<Reeve.Application.Abstractions.IClusterBus>(),
            new DeviceIngestViewPending(), new InstalledDeviceState()));
        var sp = services.BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var ssrfGuard = new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var wiring = new DefaultSubFacadeWiring(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            index,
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
        return (wiring, index);
    }

    [Fact]
    public void Wire_uses_the_real_filtered_wrappers_for_all_three_permissions()
    {
        var (wiring, _) = Build();

        var bag = wiring.Wire(
            new[] { PluginPermissions.DevicesRead, PluginPermissions.DevicesControl, PluginPermissions.PluginsInvoke },
            PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag[typeof(IDeviceReadAccess)].Should().BeOfType<PluginDeviceReadAccess>();
        bag[typeof(IDeviceControlAccess)].Should().BeOfType<PluginDeviceControlAccess>();
        bag[typeof(IPeerPluginInvoke)].Should().BeOfType<PluginPeerInvokeAccess>();
    }

    [Fact]
    public async Task Wire_hands_the_context_plugin_type_to_the_peer_as_the_caller_type()
    {
        PeerCallContext? received = null;
        var peerId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPeerCallableInstances().Returns(
            [(peerId, "peer.type", new CapturingPeer(caller => received = caller))]);
        var (wiring, _) = Build(manager);
        var bag = wiring.Wire(
            new[] { PluginPermissions.PluginsInvoke }, PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ((IPeerPluginInvoke)bag[typeof(IPeerPluginInvoke)]).InvokeAsync("peer.type", "{}", null, guard.Token);

        received.Should().NotBeNull();
        received!.CallerPluginTypeId.Should().Be("p.type");
    }

    private sealed class CapturingPeer(Action<PeerCallContext> capture) : IPeerCallHandler
    {
        public Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct)
        {
            capture(caller);
            return Task.FromResult("ok");
        }
    }

    [Fact]
    public void Wire_omits_control_when_only_read_granted()
    {
        var (wiring, _) = Build();

        var bag = wiring.Wire(new[] { PluginPermissions.DevicesRead }, PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag.Should().ContainKey(typeof(IDeviceReadAccess));
        bag.Should().NotContainKey(typeof(IDeviceControlAccess));
    }

    [Fact]
    public async Task Wired_control_wrapper_denies_an_out_of_scope_other_device()
    {
        var (wiring, index) = Build();
        var other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
        var otherLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d3");
        index.Upsert("0xotherlock", new OwnedDevice(other, otherLockId, "lock"));

        var bag = wiring.Wire(new[] { PluginPermissions.DevicesControl }, PluginDeviceTypeScope.FromNames(["Climate"]), PluginEgressScope.DenyAll, Ctx());
        var control = (IDeviceControlAccess)bag[typeof(IDeviceControlAccess)];

        var act = async () => await control.SetRawPropertiesAsync(
            otherLockId, new Dictionary<string, System.Text.Json.JsonElement>(), CancellationToken.None);

        await act.Should().ThrowAsync<PluginPermissionDeniedException>()
            .Where(e => e.Code == PluginPermissions.DevicesControl);
    }

    [Fact]
    public void A_plugin_is_handed_no_unscoped_device_or_workflow_service_whatever_it_is_granted()
    {
        var (wiring, _) = Build();

        var bag = wiring.Wire(
            typeof(PluginPermissions).GetFields().Where(field => field.IsLiteral && field.FieldType == typeof(string)).Select(field => (string)field.GetRawConstantValue()!).ToArray(),
            PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, Ctx());

        bag.Should().ContainKey(typeof(IDeviceReadAccess));
        bag.Should().ContainKey(typeof(IDeviceControlAccess));
        bag.Values.Should().NotContain(facade =>
            facade is Reeve.Application.Devices.IDeviceService
            || facade is Reeve.PluginAbstractions.Devices.IDeviceService
            || facade is Reeve.PluginAbstractions.Automations.IWorkflowService
            || facade is Reeve.Application.Automations.IWorkflowService
            || facade is Reeve.Application.Scenes.ISceneService);
    }
}
