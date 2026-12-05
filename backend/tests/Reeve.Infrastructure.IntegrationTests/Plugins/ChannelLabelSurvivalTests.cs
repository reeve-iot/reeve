using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Authentication;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAuthoring.Building;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class ChannelLabelSurvivalTests
{
    public ChannelLabelSurvivalTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 7, 22, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Override_survives_the_capability_sweep_on_rediscovery_and_still_projects()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var user = CreateHouseholdMember(db, clock.UtcNow);
        db.SaveAll();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceDiscoveredAsync(TwoGangOutlet("outlet-one", "Left", "Right"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var deviceId = (await db.LogicalDevices.SingleAsync()).Id;

        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 0, "Kitchen Plug"));
        await db.SaveAllAsync();

        await sink.DeviceDiscoveredAsync(TwoGangOutlet("outlet-one", "Left", "Right"), CancellationToken.None);

        db.ChangeTracker.Clear();
        (await db.DeviceChannelLabels.CountAsync(l => l.LogicalDeviceId == deviceId && l.ChannelIndex == 0))
            .Should().Be(1, "the capability sweep removes DeviceCapability rows only — never DeviceChannelLabel rows");

        var detail = await CreateDeviceService(db, clock).GetTypedDeviceAsync(user.Id, deviceId);
        var labels = ChannelLabelsOf(detail.AvailabilityDescriptor!, "outlet.channels");
        labels.Single(l => l.Index == 0).Label.Should().Be("Kitchen Plug", "the surviving override still overlays the descriptor");
        labels.Single(l => l.Index == 1).Label.Should().Be("Right", "an un-overridden gang keeps the driver label");
    }

    [Fact]
    public async Task Override_survives_a_plugin_resync_and_still_projects()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var user = CreateHouseholdMember(db, clock.UtcNow);
        db.SaveAll();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceDiscoveredAsync(TwoGangOutlet("outlet-two", "Left", "Right"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var deviceId = (await db.LogicalDevices.SingleAsync()).Id;
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 0, "Kitchen Plug"));
        await db.SaveAllAsync();

        var inputPlugin = new ResyncReDiscoversPlugin(ct =>
            sink.DeviceDiscoveredAsync(TwoGangOutlet("outlet-two", "Left", "Right"), ct));
        var pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
        pluginInstanceManager.GetInputPlugin(instanceId).Returns(inputPlugin);
        var service = CreatePluginManagementService(db, clock, pluginInstanceManager);

        var response = await service.TriggerResyncAsync(Guid.NewGuid(), instanceId, CancellationToken.None);
        response.Status.Should().Be("Accepted");
        inputPlugin.ResyncCount.Should().Be(1, "the Resync must actually delegate to the input plugin");

        db.ChangeTracker.Clear();
        (await db.DeviceChannelLabels.CountAsync(l => l.LogicalDeviceId == deviceId && l.ChannelIndex == 0))
            .Should().Be(1, "a Resync reaches the capability sweep, which must never touch DeviceChannelLabel rows");

        var detail = await CreateDeviceService(db, clock).GetTypedDeviceAsync(user.Id, deviceId);
        var labels = ChannelLabelsOf(detail.AvailabilityDescriptor!, "outlet.channels");
        labels.Single(l => l.Index == 0).Label.Should().Be("Kitchen Plug", "the override survives the Resync and still overlays the descriptor");
    }

    [Fact]
    public async Task Genuine_logical_device_deletion_cascades_override_rows_away()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);

        var deviceId = Guid.NewGuid();
        SeedChannelDescriptorOutlet(db, clock, deviceId, "outlet-three");
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 0, "Kitchen Plug"));
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "By the door"));
        await db.SaveAllAsync();

        (await db.DeviceChannelLabels.CountAsync(l => l.LogicalDeviceId == deviceId))
            .Should().Be(2, "precondition: two overrides are stored for the device");

        db.ChangeTracker.Clear();
        var device = await db.LogicalDevices.SingleAsync(d => d.Id == deviceId);
        db.LogicalDevices.Remove(device);
        await db.SaveAllAsync();

        db.ChangeTracker.Clear();
        (await db.DeviceChannelLabels.CountAsync(l => l.LogicalDeviceId == deviceId))
            .Should().Be(0, "a genuine LogicalDevices.Remove cascades the override rows away (the cascade is intended and sufficient)");
    }

    [Fact]
    public async Task Driver_relabelling_the_same_index_does_not_dislodge_the_override()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var user = CreateHouseholdMember(db, clock.UtcNow);
        db.SaveAll();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceDiscoveredAsync(TwoGangOutlet("outlet-four", "State", "Right"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var deviceId = (await db.LogicalDevices.SingleAsync()).Id;
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 0, "By the door"));
        await db.SaveAllAsync();

        await sink.DeviceDiscoveredAsync(TwoGangOutlet("outlet-four", "Left", "Right"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var device = await db.LogicalDevices
            .Include(d => d.Sources).ThenInclude(s => s.CurrentState)
            .SingleAsync(d => d.Id == deviceId);
        var stored = device.Sources.Single().CurrentState!.CapabilityDescriptorJson!
            .Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options);
        ChannelLabelsOf(stored!, "outlet.channels").Single(l => l.Index == 0).Label.Should().Be("Left",
            "the persisted RAW descriptor reflects the driver relabel");

        var detail = await CreateDeviceService(db, clock).GetTypedDeviceAsync(user.Id, deviceId);
        var labels = ChannelLabelsOf(detail.AvailabilityDescriptor!, "outlet.channels");
        labels.Single(l => l.Index == 0).Label.Should().Be("By the door",
            "the override is keyed on (root, index) — a driver relabelling the same index must not dislodge it");
    }

    [Fact]
    public async Task Override_follows_the_logical_device_across_a_source_flip()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);

        var instanceA = Guid.NewGuid();
        var instanceB = Guid.NewGuid();
        db.SeedPluginInstance(instanceA);
        db.SeedPluginInstance(instanceB);
        var user = CreateHouseholdMember(db, clock.UtcNow);

        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-five-a", "Metered Outlet", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceA);
        var sourceA = device.Sources.Single();
        var sourceB = new DeviceSource(instanceB, "outlet-five-b", "Outlet", null, clock.UtcNow);
        device.AttachSource(sourceB, clock.UtcNow);
        device.RecordSourceHealth(sourceB.Id, SourceHealth.Online, clock.UtcNow);

        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            sourceA.Id, null, clock.UtcNow, clock.UtcNow,
            capabilityDescriptorJson: TwoGangDescriptorDoc("Left", "Right")));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            sourceB.Id, null, clock.UtcNow, clock.UtcNow,
            capabilityDescriptorJson: TwoGangDescriptorDoc("Bee-Zero", "Bee-One")));

        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 0, "Kitchen Plug"));
        await db.SaveAllAsync();

        db.ChangeTracker.Clear();
        var beforeFlip = await CreateDeviceService(db, clock).GetTypedDeviceAsync(user.Id, deviceId);
        var labelsA = ChannelLabelsOf(beforeFlip.AvailabilityDescriptor!, "outlet.channels");
        labelsA.Single(l => l.Index == 0).Label.Should().Be("Kitchen Plug");
        labelsA.Single(l => l.Index == 1).Label.Should().Be("Right", "active source A projects its own driver label at the un-overridden gang");

        db.ChangeTracker.Clear();
        var tracked = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == deviceId);
        tracked.RecordSourceHealth(sourceA.Id, SourceHealth.Offline, clock.UtcNow.AddMinutes(1));
        await db.SaveAllAsync();

        db.ChangeTracker.Clear();
        var afterFlip = await CreateDeviceService(db, clock).GetTypedDeviceAsync(user.Id, deviceId);
        var labelsB = ChannelLabelsOf(afterFlip.AvailabilityDescriptor!, "outlet.channels");
        labelsB.Single(l => l.Index == 1).Label.Should().Be("Bee-One", "the active source flipped A→B (un-overridden gang shows B's driver label)");
        labelsB.Single(l => l.Index == 0).Label.Should().Be("Kitchen Plug",
            "the override follows the logical device across a source flip (the gang names live on the logical device)");
    }

    private static IReadOnlyList<ChannelLabel> ChannelLabelsOf(CapabilityAvailabilityDescriptor descriptor, string capabilityKey) =>
        descriptor.Capabilities.Single(c => c.Key == capabilityKey).ChannelLabels!;

    private static DiscoveredOutletDevice TwoGangOutlet(string sourceId, string label0, string label1) =>
        new(sourceId, "Metered Outlet", sourceId,
            Channels: [new DiscoveredSwitchChannel(0, label0, "state_l1", true),
                       new DiscoveredSwitchChannel(1, label1, "state_l2", true)]);

    private static CapabilityAvailabilityDescriptor TwoGangDescriptor(string label0, string label1) =>
        CanonicalAvailability.For(DeviceType.Outlet)
            .Channels("outlet.channels", controllable: true, [new ChannelDeclaration(0, null, label0), new ChannelDeclaration(1, null, label1)])
            .Build();

    private static JsonDocument TwoGangDescriptorDoc(string label0, string label1) =>
        JsonSerializer.SerializeToDocument(TwoGangDescriptor(label0, label1), CapabilityDescriptorSerialization.Options);

    private static void SeedChannelDescriptorOutlet(ReeveDbContext db, TestClock clock, Guid deviceId, string externalId)
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, externalId, "Metered Outlet", "Outlet", null, DeviceAvailability.Online, clock.UtcNow);
        var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            activeSourceId, null, clock.UtcNow, clock.UtcNow,
            capabilityDescriptorJson: TwoGangDescriptorDoc("Left", "Right")));
    }

    private static User CreateHouseholdMember(ReeveDbContext db, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        return user;
    }

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId, TestClock clock, IDeviceRealtimeNotifier notifier)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private static DeviceService CreateDeviceService(ReeveDbContext db, TestClock clock)
    {
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var manager = new PluginInstanceManager(
            registry,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            TestDomainMetrics.Create(),
            Substitute.For<Reeve.Application.Plugins.Validation.IPluginPreflightValidator>(),
            new NoOpCompatibilityEnforcer(),
            instanceRows: new TablePluginInstanceRowStore(Substitute.For<IServiceScopeFactory>()),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            assemblyPaths: new InstalledAssemblyPaths(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()), Substitute.For<IServiceScopeFactory>(), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));


        var deviceAuthz = new AuthorizationService(db, HomeConfigs.Over(db), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        return new DeviceService(
            db,
            clock,
            manager,
            Substitute.For<IDeviceRealtimeNotifier>(),
            TestDomainMetrics.Create(),
            Substitute.For<IAuditWriter>(),
            authorizationService: deviceAuthz,
            currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(db, Substitute.For<IMemoryCache>(), deviceAuthz, deviceAccessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None());
    }

    private static PluginManagementService CreatePluginManagementService(
        ReeveDbContext db, TestClock clock, IPluginInstanceManager pluginInstanceManager)
    {
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            Substitute.For<IPluginAssemblyChangeStore>(),
            Substitute.For<IAuditWriter>(),
            settingsStore,
            Substitute.For<IAuthorizationService>(),
            clock,
            new TestOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(db),
            Reeve.Workloads.Testing.HostModuleStore.Context(db),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager));
    }

    private static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock, IDeviceRealtimeNotifier notifier)
    {
        var connectionString = dbContext.Database.GetConnectionString();
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(notifier);
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }

    private sealed class TestOptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class ResyncReDiscoversPlugin(Func<CancellationToken, Task> onResync) : IInputPlugin
    {
        public int ResyncCount { get; private set; }
        public bool SupportsTypedCommands => false;

        public async Task TriggerResyncAsync(CancellationToken cancellationToken)
        {
            ResyncCount++;
            await onResync(cancellationToken);
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Resync must not dispatch a command.");
        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Resync must not dispatch a command.");
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
