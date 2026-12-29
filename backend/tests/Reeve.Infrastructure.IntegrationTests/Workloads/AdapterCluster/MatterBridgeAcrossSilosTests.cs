using System.Collections.Frozen;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Cluster;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

[Collection("InfrastructureIntegration")]
public sealed class MatterBridgeAcrossSilosTests : IAsyncLifetime
{
    private const string PairingCode = "MT:TEST-PAIRING-CODE";

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly Guid bridgeId = Guid.NewGuid();
    private readonly Guid bridgeUserId = Guid.NewGuid();
    private readonly Guid operatorId = Guid.NewGuid();
    private readonly Guid deviceId = Guid.NewGuid();

    private ReeveDbContext database = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        database = await TestDbContextFactory.CreateAsync();
        await database.SeedUserAsync(operatorId);
        cluster = await BackendTestCluster.StartAsync(2, AddMatterBridge);
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await database.DisposeAsync();
    }

    [Fact]
    public async Task A_bridge_that_moved_to_another_silo_is_served_there_and_still_reached_from_its_old_one()
    {
        var (first, second) = (cluster.Silos[0], cluster.Silos[1]);
        await using var bridge = new TestAdapter(bridgeId, first.Gateway());
        bridge.Answer = (command, _) => Task.FromResult(AnswerOf(bridge, command));
        await LinkRunsOnlyOnAsync(first, bridge);
        bridge.Gateway = second.Gateway();

        bridge.LoseConnection();
        await cluster.EverySiloFindsAsync(bridgeId, second);
        await LinkRunsOnlyOnAsync(second, bridge);

        await ReportSwitchedOnAsync(first);
        await Spin.UntilAsync(() => StatesOf(bridge).Count > 0, Generous, "the state change did not reach the bridge");
        StatesOf(bridge).Should().Equal((deviceId.ToString(), true));

        (await OpenPairingWindowAsync(first))!.QrCodePayload.Should().Be(PairingCode);
    }

    private static MatterBridgeIntegrationHost HostOf(ClusterSilo silo) => silo.Main.GetRequiredService<MatterBridgeIntegrationHost>();

    private static AdapterCommandResponse AnswerOf(TestAdapter bridge, AdapterCommand command)
    {
        if (command.CommandKind == MatterBridgeCommandKinds.CommissioningRequest)
        {
            bridge.Publish(
                new MatterBridgeCommissioningState(
                    Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001, QrCodePayload: PairingCode),
                MatterBridgeDataKinds.Commissioning,
                MatterBridgeJsonContext.Default.MatterBridgeCommissioningState);
        }

        return TestAdapter.Echo(command);
    }

    private static IReadOnlyList<(string Device, bool? On)> StatesOf(TestAdapter bridge) =>
    [
        .. bridge.ReceivedInThisSession
            .Where(command => command.CommandKind == MatterBridgeCommandKinds.State)
            .Select(command => JsonSerializer.Deserialize(command.PayloadJson!, MatterBridgeJsonContext.Default.MatterBridgeStateMessage)!)
            .Select(state => (state.LogicalDeviceId, state.CanonicalState["light.isOn"]?.Toggle)),
    ];

    private Task LinkRunsOnlyOnAsync(ClusterSilo holder, TestAdapter bridge) =>
        Spin.UntilAsync(
            () => cluster.Silos.All(silo => HostOf(silo).LinkRunning == (silo == holder))
                && bridge.ReceivedInThisSession.Any(command => command.CommandKind == MatterBridgeCommandKinds.ExposeSnapshot),
            Generous,
            $"the link does not run on {holder.Name} alone");

    private Task ReportSwitchedOnAsync(ClusterSilo silo) =>
        silo.Main.GetRequiredService<InfrastructureTypedDeviceStateFeed>().PublishAsync(
            new TypedDeviceSnapshot(deviceId, "source", nameof(DeviceType.Light), true, new Dictionary<string, JsonElement>(), DateTimeOffset.UtcNow),
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) },
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(deviceId, 1, []),
            CancellationToken.None);

    private async Task<MatterBridgeCommissioningStateResponse?> OpenPairingWindowAsync(ClusterSilo silo)
    {
        await using var scope = silo.Main.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MatterBridgeIntegrationService>().OpenCommissioningWindowAsync(operatorId);
    }

    private void AddMatterBridge(IServiceCollection services)
    {
        services.AddAdapterSessions();
        services.AddIngestViewCaching();
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(database.Database.GetConnectionString())
            .WithApplicationServices()
            .Options));

        services.AddSingleton(InstalledBridge());
        services.AddSingleton<IWorkloadSessionSink>(provider => new MatterBridgeSessionSink(
            provider.GetRequiredService<DevicePipelineWorkloadSessionSink>(),
            provider.GetRequiredService<MatterBridgeIntegrationHost>(),
            provider.GetRequiredService<IApplicationWorkloadLocator>(),
            provider.GetRequiredService<ILogger<MatterBridgeSessionSink>>()));

        services.AddSingleton<InfrastructureDeviceStateFeed>();
        services.AddSingleton<InfrastructureTypedDeviceStateFeed>();
        services.AddSingleton<InfrastructureDeviceEventFeed>();
        services.AddSingleton(Substitute.For<IPluginDeviceOwnershipIndex>());
        services.AddSingleton(Substitute.For<IPluginSystemUserResolver>());
        services.AddSingleton(Substitute.For<IMatterBridgeLiveStateReader>());
        services.AddSingleton(HostServices());
        services.AddSingleton(ViewOf(new MatterBridgeState(
            new MatterBridgeOptions(Enabled: true, BridgeIdentityId: bridgeUserId),
            new[] { deviceId }.ToFrozenDictionary(id => id, _ => new MatterDeviceExposure(null, null, null)),
            FrozenDictionary<Guid, MatterSceneExposure>.Empty)));
        services.AddSingleton(ViewOf(DeviceState.Load([new DeviceRow(deviceId, "Lamp", nameof(DeviceType.Light), null, [])])));
        services.AddSingleton(ViewOf(AccessState.Build(new AccessRows([], [], [], [], []))));
        services.AddSingleton(ViewOf(new PluginConfig(1, null!, null!, null!, PluginGrantState.Build([], null), null!)));

        services.AddSingleton<MatterBridgeStateSignal>();
        services.AddSingleton<IMatterBridgeSessionChannel, WorkloadRegistryMatterBridgeSessionChannel>();
        services.AddSingleton<MatterBridgeIntegrationHost>();
        services.AddSingleton<IMatterBridgeIntegrationHost>(provider => provider.GetRequiredService<MatterBridgeIntegrationHost>());
        services.AddHostedService(provider => provider.GetRequiredService<MatterBridgeIntegrationHost>());
        services.AddSingleton(provider => new ReplicaProcessIdentity(
            new StubReplicaIdentity(provider.GetRequiredService<BackendReplicas>().Self.ReplicaId)));
        services.AddHostedService<MatterBridgeRemotePublisher>();
        services.AddReplicaRequestHandler<MatterBridgeLinkRequestHandler, MatterBridgeLinkRequest, MatterBridgeLinkAnswer>();

        services.AddSingleton(Substitute.For<IAuthorizationService>());
        services.AddSingleton(Substitute.For<IDeviceService>());
        services.AddSingleton(Substitute.For<IDeviceExposureMetadataStore>());
        services.AddSingleton<IDeploymentCapabilities>(DeploymentCapabilities.All);
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(),
            TestDbContextFactory.DataProtectionProvider,
            provider.GetRequiredService<ILogger<IntegrationSettingsStore>>()));
        services.AddScoped<IIntegrationSettingsStore>(provider => provider.GetRequiredService<IntegrationSettingsStore>());
        services.AddScoped<MatterBridgeIntegrationService>();
    }

    private IApplicationWorkloadLocator InstalledBridge()
    {
        var workloads = Substitute.For<IApplicationWorkloadLocator>();
        workloads.Known(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId).Returns(bridgeId);
        workloads.FindAsync(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, Arg.Any<CancellationToken>())
            .Returns((Guid?)bridgeId);
        workloads.IsCurrentAsync(
                bridgeId, MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, Arg.Any<CancellationToken>())
            .Returns(true);
        return workloads;
    }

    private IPluginHostServicesFactory HostServices()
    {
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(bridgeUserId, Arg.Any<CancellationToken>()).Returns([VisibleDevice()]);
        var services = Substitute.For<IPluginHostServices>();
        services.TryGet<IDeviceReadAccess>().Returns(read);
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(services);
        return factory;
    }

    private static IConfigView<TState> ViewOf<TState>(TState state)
        where TState : class
    {
        var view = Substitute.For<IConfigView<TState>>();
        view.TryGet().Returns(state);
        return view;
    }

    private DeviceSummary VisibleDevice() => new()
    {
        Id = deviceId,
        SourceId = "source",
        FriendlyName = "Lamp",
        DeviceType = nameof(DeviceType.Light),
        Availability = "Online",
        RoomId = null,
        RoomName = null,
        CategoryId = null,
        CategoryKey = null,
        CategoryName = null,
        CapturedAtUtc = DateTimeOffset.UnixEpoch,
        LastSeenAtUtc = DateTimeOffset.UnixEpoch,
        Freshness = "Fresh",
        IsControllable = true,
        EffectiveAccess = new EffectiveDeviceAccess
        {
            DeviceId = deviceId,
            CanView = true,
            CanControl = true,
            ResolutionSource = "Role",
            OverrideMode = null,
            IsTimeRestricted = false,
            IsWithinAllowedWindow = true,
        },
        UnmappedProperties = [],
        Capabilities = null,
        AvailabilityDescriptor = null,
        CanonicalState = null,
        PluginTypeId = null,
        PluginDisplayName = null,
        LocationSubject = null,
        Silent = false,
        RetiredAtUtc = null,
        ReplacedByDeviceId = null,
        ReplacedByFriendlyName = null,
        ReplacementRemoved = false,
        ExcludeFromAverageTemperature = false,
        LastEvent = null,
    };
}
