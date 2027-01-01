using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.Workloads.Testing;
using Reeve.Tests.Shared;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class SinkOwnerAfterMergeTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 9, 9, 0, 0, TimeSpan.Zero);

    private static DiscoveredLightDevice Plug(string sourceId) =>
        new(sourceId, sourceId, null, new DiscoveredToggleFeature("state", "On", true));

    [Fact]
    public async Task A_removal_after_the_source_was_merged_away_detaches_it_from_the_merge_target_and_records_the_event()
    {
        await using var world = await World.CreateAsync(Plug("plug-a"), Plug("plug-b"));
        await world.MergeAAsync();

        await world.Sink.DeviceRemovedAsync("plug-a", CancellationToken.None);

        world.Db.ChangeTracker.Clear();
        (await world.SourcesOfAsync(world.TargetId)).Should().Equal(
            new[] { "plug-b" }, "the removed source leaves the device it was merged into");
        (await world.Db.DeviceSources.AsNoTracking().AnyAsync(source => source.Id == world.SourceAId)).Should().BeFalse(
            "a detached row that is not deleted keeps (plugin instance, external id) taken");
        (await world.Db.DeviceModelEvents.AsNoTracking().Select(item => item.Origin + ":" + item.SourceId).ToListAsync())
            .Should().Contain($"source-removed:{world.SourceAId}");
    }

    [Fact]
    public async Task A_source_removed_after_a_merge_can_be_discovered_again_under_the_same_external_id()
    {
        await using var world = await World.CreateAsync(Plug("plug-a"), Plug("plug-b"));
        await world.MergeAAsync();
        await world.Sink.DeviceRemovedAsync("plug-a", CancellationToken.None);

        await world.Sink.DeviceDiscoveredAsync(Plug("plug-a"), CancellationToken.None);

        world.Db.ChangeTracker.Clear();
        (await world.Db.DeviceSources.AsNoTracking().CountAsync(source => source.ExternalId == "plug-a")).Should().Be(1);
        var reborn = await world.Db.LogicalDevices.AsNoTracking()
            .SingleAsync(device => device.Sources.Any(source => source.ExternalId == "plug-a"));
        reborn.Id.Should().NotBe(world.TargetId, "the rediscovered source is a new device, not the merge target");
    }

    [Fact]
    public async Task An_availability_report_after_a_merge_is_written_to_the_source_on_the_merge_target()
    {
        await using var world = await World.CreateAsync(Plug("plug-a"), Plug("plug-b"));
        await world.Sink.DeviceAvailabilityChangedAsync("plug-a", true, CancellationToken.None);
        await world.MergeAAsync();

        await world.Sink.DeviceAvailabilityChangedAsync("plug-a", false, CancellationToken.None);

        world.Db.ChangeTracker.Clear();
        (await world.Db.DeviceSources.AsNoTracking().SingleAsync(source => source.Id == world.SourceAId)).Health
            .Should().Be(SourceHealth.Offline);
    }

    [Fact]
    public async Task A_device_event_after_a_merge_is_recorded_on_the_merge_target()
    {
        await using var world = await World.CreateAsync(Remote("remote-a"), Remote("remote-b"));
        await world.MergeAAsync();

        await world.Sink.DeviceEventOccurredAsync(
            "remote-a",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.SceneControllerScene, new DeviceEventPayload(SceneId: "movie"), At),
            cancellationToken: CancellationToken.None);

        world.Db.ChangeTracker.Clear();
        (await world.Db.DeviceEventLogs.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync())
            .Should().Equal(world.TargetId);
    }

    [Fact]
    public async Task A_state_report_after_a_merge_is_stored_on_the_source_of_the_merge_target()
    {
        await using var world = await World.CreateAsync(Plug("plug-a"), Plug("plug-b"));
        await world.MergeAAsync();
        world.Notifier.ClearReceivedCalls();

        await world.Sink.DeviceStateChangedAsync("plug-a", """{"state":"ON"}""", CancellationToken.None);
        await world.Sink.WaitForSinkFlushAsync();

        world.Notifier.ReceivedCalls()
            .Select(call => call.GetArguments()[0])
            .OfType<DeviceSourceStateChangedEvent>()
            .Select(message => message.DeviceId)
            .Should().NotBeEmpty().And.OnlyContain(id => id == world.TargetId, "the state belongs to the device that owns the source now");
        world.Notifier.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<DeviceStateChangedEvent>()
            .Should().BeEmpty("the merged source is a backup of the target");
        world.Db.ChangeTracker.Clear();
        var state = await world.Db.DeviceCurrentStates.AsNoTracking().SingleAsync(row => row.DeviceSourceId == world.SourceAId);
        state.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("ON");
        (await world.SourcesOfAsync(world.TargetId)).Should().BeEquivalentTo("plug-a", "plug-b");
    }

    [Fact]
    public async Task A_capability_descriptor_after_a_merge_is_published_for_the_merge_target()
    {
        await using var world = await World.CreateAsync(Plug("plug-a"), Plug("plug-b"));
        await world.MergeAAsync();
        world.Notifier.ClearReceivedCalls();

        await world.Sink.DeviceCapabilitiesChangedAsync(
            "plug-a", CanonicalAvailability.For(DeviceType.Light).Toggle("light.isOn", controllable: true).Build(), CancellationToken.None);
        await world.Sink.WaitForSinkFlushAsync();

        var published = world.Notifier.ReceivedCalls()
            .Select(call => call.GetArguments()[0])
            .OfType<DeviceSourceStateChangedEvent>()
            .ToList();
        published.Should().ContainSingle().Which.DeviceId.Should().Be(world.TargetId);
        published[0].DeviceSourceId.Should().Be(world.SourceAId);
        world.Notifier.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<DeviceStateChangedEvent>()
            .Should().BeEmpty("the merged source is a backup of the target");
    }

    private static DiscoveredSceneControllerDevice Remote(string sourceId) =>
        new(sourceId, sourceId, null, [DeviceEventTypeTokens.SceneControllerScene]);

    private sealed class World : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly Guid userId = Guid.NewGuid();
        private readonly TestClock clock = new(At);

        private World(ReeveDbContext db, ServiceProvider provider, InfrastructureDeviceEventSink sink, IDeviceRealtimeNotifier notifier)
        {
            Db = db;
            Notifier = notifier;
            this.provider = provider;
            Sink = sink;
        }

        public ReeveDbContext Db { get; }

        public IDeviceRealtimeNotifier Notifier { get; }

        public InfrastructureDeviceEventSink Sink { get; }

        public Guid SourceAId { get; private set; }

        public Guid DeviceAId { get; private set; }

        public Guid TargetId { get; private set; }

        public static async Task<World> CreateAsync(TypedDiscoveredDevice a, TypedDiscoveredDevice b)
        {
            var db = await TestDbContextFactory.CreateAsync();
            var clock = new TestClock(At);
            var instanceId = Guid.NewGuid();
            db.SeedPluginInstance(instanceId);
            db.SeedUser(Guid.NewGuid());
            db.SaveAll();
            var notifier = Substitute.For<IDeviceRealtimeNotifier>();
            var provider = CreateProvider(db, clock, notifier);
            var sink = new InfrastructureDeviceEventSink(instanceId,
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<DeviceIngestViewCache>(),
                new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
                new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
                new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
                clock,
                Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
            var world = new World(db, provider, sink, notifier);
            await sink.DeviceDiscoveredAsync(a, CancellationToken.None);
            await sink.DeviceDiscoveredAsync(b, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            db.ChangeTracker.Clear();
            var deviceA = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Sources.Any(s => s.ExternalId == a.SourceId));
            world.DeviceAId = deviceA.Id;
            world.SourceAId = deviceA.Sources.Single().Id;
            world.TargetId = (await db.LogicalDevices.SingleAsync(d => d.Sources.Any(s => s.ExternalId == b.SourceId))).Id;
            db.ChangeTracker.Clear();
            return world;
        }

        public async Task MergeAAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            var operatorDb = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await Logical(operatorDb).MergeAsync(TargetId, DeviceAId);
        }

        public async Task<List<string>> SourcesOfAsync(Guid deviceId) =>
            await Db.DeviceSources.AsNoTracking()
                .Where(source => EF.Property<Guid>(source, "LogicalDeviceId") == deviceId)
                .Select(source => source.ExternalId).ToListAsync();

        private LogicalDeviceService Logical(ReeveDbContext operatorDb)
        {
            var currentUser = Substitute.For<ICurrentUserAccessor>();
            currentUser.UserId.Returns(userId);
            currentUser.Principal.Returns((ClaimsPrincipal?)null);
            var authorization = Substitute.For<IAuthorizationService>();
            authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
                .Returns(call => Task.FromResult(new EffectiveDeviceAccessResponse((Guid)call[1], true, true, "RolePermissions", null)));
            authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { "devices.view", "devices.control", "devices.manage" }));
            var signal = Substitute.For<IDeviceModelJobSignal>();
            var gate = GateTestKit.Gate(operatorDb, new EfDeviceModelJobStore(operatorDb, signal, TimeProvider.System), signal);
            return new LogicalDeviceService(operatorDb, gate, signal, clock, Substitute.For<ILogicalDeviceRealtimeNotifier>(),
                NullLogger<LogicalDeviceService>.Instance, currentUser, authorization,
                Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(operatorDb), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
        }

        private static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock, IDeviceRealtimeNotifier notifier)
        {
            var connectionString = dbContext.Database.GetConnectionString();
            var services = new ServiceCollection();
            GateTestKit.AddGate(services);
            services.AddLogging();
            services.AddIngestViewCaching();
            services.AddScoped(sp => new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
            services.AddSingleton<ISystemClock>(clock);
            services.AddSingleton(notifier);
            services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddSingleton(Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
            services.AddSingleton(NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton(Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
            services.AddSingleton<TelemetryLastValues>();
            return services.BuildServiceProvider();
        }

        public async ValueTask DisposeAsync()
        {
            await Sink.DisposeAsync();
            await provider.DisposeAsync();
            await Db.DisposeAsync();
        }
    }
}
