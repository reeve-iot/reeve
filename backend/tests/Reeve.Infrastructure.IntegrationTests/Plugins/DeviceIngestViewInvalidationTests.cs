using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class DeviceIngestViewInvalidationTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 3, 8, 0, 0, TimeSpan.Zero);

    private static readonly DeviceCapabilityDefinition Power = new("power", "Power", true, null, null);

    private static readonly DeviceCapabilityDefinition Level = new("level", "Level", false, "%", null);

    [Fact]
    public async Task Recording_source_health_drops_the_cached_view()
    {
        await using var rig = await ArrangeAsync();
        await rig.WarmAsync();

        using var scope = rig.Provider.CreateScope();
        var runtime = new PluginDeviceRuntimeService(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            rig.Clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            new NoOpDeviceRealtimeNotifier(),
            NullLogger<PluginDeviceRuntimeService>.Instance,
            rig.Cache,
            new FakeLiveDeviceStates());
        await runtime.RecordSourceHealthAsync(
            rig.DeviceId, rig.SourceId, ContractSourceHealth.Offline, Start.AddSeconds(1));

        await rig.ReadTwiceAsync();
        rig.Reads.Of(rig.DeviceId).Should().Be(2, "the health write moved the view, so exactly one read follows it");
    }

    [Fact]
    public async Task A_tracked_change_saved_inside_a_transaction_drops_the_view_only_when_it_commits()
    {
        await using var rig = await ArrangeAsync();
        await rig.WarmAsync();

        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == rig.DeviceId);
            device.SetFreshnessTtlSecondsOverride(120, Start.AddMinutes(1));
            await context.SaveChangesAsync();
            await rig.ReadTwiceAsync();
            rig.Reads.Of(rig.DeviceId).Should().Be(1, "the save is not committed yet");

            await transaction.CommitAsync();
        }

        await rig.ReadTwiceAsync();
        rig.Reads.Of(rig.DeviceId).Should().Be(2);
    }

    [Fact]
    public async Task A_tracked_change_in_a_rolled_back_transaction_keeps_the_view()
    {
        await using var rig = await ArrangeAsync();
        await rig.WarmAsync();

        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == rig.DeviceId);
            device.SetFreshnessTtlSecondsOverride(120, Start.AddMinutes(1));
            await context.SaveChangesAsync();

            await transaction.RollbackAsync();
        }

        await rig.ReadTwiceAsync();
        rig.Reads.Of(rig.DeviceId).Should().Be(1, "nothing was stored");
    }

    [Fact]
    public async Task A_removed_source_resets_its_device_when_the_removal_commits_and_never_after_a_rollback()
    {
        await using var rig = await ArrangeAsync();
        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Remove(await context.DeviceSources.SingleAsync(source => source.Id == rig.SourceId));
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        rig.States.Resets.Should().BeEmpty();
        context.ChangeTracker.Clear();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Remove(await context.DeviceSources.SingleAsync(source => source.Id == rig.SourceId));
            await context.SaveChangesAsync();
            rig.States.Resets.Should().BeEmpty();
            await transaction.CommitAsync();
        }

        rig.States.Resets.Should().ContainSingle().Which.Should().Equal(rig.DeviceId);
    }

    [Fact]
    public async Task A_capability_written_outside_a_transaction_drops_the_view()
    {
        await using var rig = await ArrangeAsync();
        var before = await rig.FilledViewAsync();

        await rig.SyncAsync(Power);

        var after = await rig.FilledViewAsync();
        after.Should().NotBeSameAs(before);
        after.Capabilities!.Value.Select(capability => capability.CapabilityKey).Should().Equal("power");
    }

    [Fact]
    public async Task A_capability_removed_by_a_sync_that_writes_nothing_else_drops_the_view()
    {
        await using var rig = await ArrangeAsync();
        await rig.SyncAsync(Power, Level);
        var before = await rig.FilledViewAsync();

        await rig.SyncAsync(Power);

        var after = await rig.FilledViewAsync();
        after.Should().NotBeSameAs(before);
        after.Capabilities!.Value.Select(capability => capability.CapabilityKey).Should().Equal("power");
    }

    [Fact]
    public async Task A_sync_of_unchanged_capabilities_keeps_the_view()
    {
        await using var rig = await ArrangeAsync();
        await rig.SyncAsync(Power, Level);
        var before = await rig.FilledViewAsync();

        await rig.SyncAsync(Power, Level);

        (await rig.Cache.GetAsync(rig.DeviceId, default)).Should().BeSameAs(before);
    }

    [Fact]
    public async Task A_capability_written_inside_a_transaction_drops_the_view_only_when_it_commits()
    {
        await using var rig = await ArrangeAsync();
        var before = await rig.FilledViewAsync();
        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await DeviceCapabilityRows.SyncAsync(context, rig.DeviceId, rig.SourceId, [Power], default);
            (await rig.Cache.GetAsync(rig.DeviceId, default)).Should().BeSameAs(before);

            await transaction.CommitAsync();
        }

        (await rig.Cache.GetAsync(rig.DeviceId, default)).Should().NotBeSameAs(before);
    }

    [Fact]
    public async Task A_capability_written_in_an_abandoned_transaction_keeps_the_view()
    {
        await using var rig = await ArrangeAsync();
        var before = await rig.FilledViewAsync();
        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        await using (await context.Database.BeginTransactionAsync())
        {
            await DeviceCapabilityRows.SyncAsync(context, rig.DeviceId, rig.SourceId, [Power], default);
        }

        (await rig.Cache.GetAsync(rig.DeviceId, default)).Should().BeSameAs(before);
    }

    [Fact]
    public async Task Moving_capabilities_drops_the_views_of_both_devices_and_moving_none_keeps_them()
    {
        await using var rig = await ArrangeAsync();
        var otherId = await rig.SeedDeviceAsync("src-2");
        await rig.SyncAsync(Power);
        var from = await rig.FilledViewAsync();
        var to = await rig.FilledViewAsync(otherId);

        await rig.MoveAsync(rig.DeviceId, otherId);

        var fromAfter = await rig.FilledViewAsync();
        var toAfter = await rig.FilledViewAsync(otherId);
        fromAfter.Should().NotBeSameAs(from);
        toAfter.Should().NotBeSameAs(to);
        fromAfter.Capabilities!.Value.Should().BeEmpty();
        toAfter.Capabilities!.Value.Should().ContainSingle();

        await rig.MoveAsync(rig.DeviceId, otherId);

        (await rig.Cache.GetAsync(rig.DeviceId, default)).Should().BeSameAs(fromAfter);
        (await rig.Cache.GetAsync(otherId, default)).Should().BeSameAs(toAfter);
    }

    [Fact]
    public async Task A_capability_given_a_friendly_name_drops_the_view()
    {
        await using var rig = await ArrangeAsync();
        await rig.SyncAsync(Power);
        var before = await rig.FilledViewAsync();
        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        (await context.DeviceCapabilities.SingleAsync(c => c.LogicalDeviceId == rig.DeviceId)).SetFriendlyName("Kettle");
        await context.SaveChangesAsync();

        var after = await rig.FilledViewAsync();
        after.Should().NotBeSameAs(before);
        after.Capabilities!.Value.Should().ContainSingle().Which.DisplayName.Should().Be("Kettle");
    }

    [Fact]
    public async Task The_capability_slots_of_many_views_are_read_with_one_statement()
    {
        await using var rig = await ArrangeAsync();
        var otherId = await rig.SeedDeviceAsync("src-2");
        await rig.SyncAsync(Power, Level);
        var views = (await rig.Cache.GetAsync([rig.DeviceId, otherId], default)).Values.ToArray();
        var before = rig.Commands.Total;

        await rig.Cache.FillCapabilitiesAsync(views, default);

        (rig.Commands.Total - before).Should().Be(1);
        views.Single(view => view.Id == rig.DeviceId).Capabilities!.Value.Should().HaveCount(2);
        views.Single(view => view.Id == otherId).Capabilities!.Value.Should().BeEmpty();
    }

    [Fact]
    public async Task The_view_carries_the_stored_times_of_each_source_from_its_one_statement()
    {
        await using var rig = await ArrangeAsync();
        await rig.SeedStateAsync(Start.AddMinutes(1), Start.AddMinutes(2));
        var before = rig.Commands.Total;

        var view = await DeviceIngestViewOf(rig);

        (rig.Commands.Total - before).Should().Be(1);
        var source = view.Sources.Single();
        source.StoredCapturedAtUtc.Should().Be(Start.AddMinutes(1));
        source.StoredLastSeenAtUtc.Should().Be(Start.AddMinutes(2));
    }

    [Fact]
    public async Task A_descriptor_only_source_gets_a_new_view_with_the_new_last_seen_time()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var replica = await home.StartReplicaAsync();
        var sink = replica.Connect(home.Instance);
        await sink.DeviceDiscoveredAsync(AnnouncementHome.Lamp("lamp"), CancellationToken.None);
        var deviceId = await home.ReadAsync(db => db.LogicalDevices.Select(device => device.Id).SingleAsync());
        var before = (await replica.Views.GetAsync(deviceId, default))!;

        await sink.DeviceDiscoveredAsync(AnnouncementHome.Lamp("lamp", dimmable: true), CancellationToken.None);

        var after = (await replica.Views.GetAsync(deviceId, default))!;
        after.Should().NotBeSameAs(before);
        after.Sources.Single().StoredCapturedAtUtc.Should().Be(before.Sources.Single().StoredCapturedAtUtc);
        after.Sources.Single().StoredLastSeenAtUtc.Should().BeAfter(before.Sources.Single().StoredLastSeenAtUtc!.Value);
    }

    [Fact]
    public async Task An_unchanged_announcement_checked_by_a_fresh_view_keeps_that_view()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var replica = await home.StartReplicaAsync();
        var sink = replica.Connect(home.Instance);
        await sink.DeviceDiscoveredAsync(AnnouncementHome.Lamp("lamp"), CancellationToken.None);
        var deviceId = await home.ReadAsync(db => db.LogicalDevices.Select(device => device.Id).SingleAsync());
        await replica.ReloadDevicesAsync();
        replica.Views.EvictLocal(deviceId);
        var fresh = (await replica.Views.GetAsync(deviceId, default))!;
        await replica.Views.FillCapabilitiesAsync([fresh], default);

        await sink.DeviceDiscoveredAsync(AnnouncementHome.Lamp("lamp"), CancellationToken.None);

        (await replica.Views.GetAsync(deviceId, default)).Should().BeSameAs(fresh);
    }

    private static async Task<DeviceIngestView> DeviceIngestViewOf(Rig rig)
    {
        using var scope = rig.Provider.CreateScope();
        return (await DeviceIngestView.LoadAsync(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), rig.DeviceId, default))!;
    }

    private static LogicalDeviceService CreateService(Rig rig, ReeveDbContext context)
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.UserId.Returns(Guid.NewGuid());
        currentUser.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
        return new LogicalDeviceService(
            context,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            rig.Clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            currentUser,
            authorization,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(context), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
    }

    private static async Task<Rig> ArrangeAsync()
    {
        var clock = new TestClock(Start);
        var seed = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        seed.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            seed, deviceId, "src-1", "Switch", "Switch", null, DeviceAvailability.Online, Start, instanceId);
        seed.SaveChanges();
        var sourceId = seed.LogicalDevices.AsNoTracking().Include(d => d.Sources).Single(d => d.Id == deviceId).Sources.Single().Id;

        var connectionString = seed.Database.GetConnectionString();
        var commands = new CommandCounter();
        var services = new ServiceCollection();
        services.AddSingleton(commands);
        services.AddLogging();
        var states = new FakeLiveDeviceStates();
        services.AddSingleton<ILiveDeviceStates>(states);
        services.AddIngestViewCaching();
        services.AddSingleton<ISystemClock>(clock);
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().AddInterceptors(commands).Options));
        return new Rig(seed, services.BuildServiceProvider(), clock, states, deviceId, sourceId);
    }

    private sealed class Rig(
        ReeveDbContext seed, ServiceProvider provider, TestClock clock, FakeLiveDeviceStates states, Guid deviceId, Guid sourceId)
        : IAsyncDisposable
    {
        public ServiceProvider Provider => provider;

        public TestClock Clock => clock;

        public FakeLiveDeviceStates States => states;

        public Guid DeviceId => deviceId;

        public Guid SourceId => sourceId;

        public CommandCounter Commands => provider.GetRequiredService<CommandCounter>();

        public async Task<DeviceIngestView> FilledViewAsync(Guid? id = null)
        {
            var view = (await Cache.GetAsync(id ?? deviceId, default))!;
            await Cache.FillCapabilitiesAsync([view], default);
            return view;
        }

        public async Task SyncAsync(params DeviceCapabilityDefinition[] capabilities)
        {
            using var scope = provider.CreateScope();
            await DeviceCapabilityRows.SyncAsync(
                scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), deviceId, sourceId, capabilities, default);
        }

        public async Task MoveAsync(Guid fromId, Guid toId)
        {
            using var scope = provider.CreateScope();
            await DeviceCapabilityRows.MoveAsync(
                scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), fromId, toId, default);
        }

        public async Task<Guid> SeedDeviceAsync(string externalId)
        {
            var id = Guid.NewGuid();
            LogicalDeviceTestBuilder.AddLogicalDevice(
                seed, id, externalId, "Other", "Switch", null, DeviceAvailability.Online, Start);
            await seed.SaveChangesAsync();
            return id;
        }

        public async Task SeedStateAsync(DateTimeOffset capturedAtUtc, DateTimeOffset lastSeenAtUtc)
        {
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, capturedAtUtc, lastSeenAtUtc));
            await seed.SaveChangesAsync();
        }

        public DeviceIngestViewCache Cache => provider.GetRequiredService<DeviceIngestViewCache>();

        public IngestViewReads Reads => provider.GetRequiredService<IngestViewReads>();

        public async Task WarmAsync() => (await Cache.GetAsync(deviceId, default)).Should().NotBeNull();

        public async Task ReadTwiceAsync()
        {
            await Cache.GetAsync(deviceId, default);
            await Cache.GetAsync(deviceId, default);
        }

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await seed.DisposeAsync();
        }
    }
}
