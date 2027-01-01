using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.HealthAlerts;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.HealthAlerts;

[Collection("InfrastructureIntegration")]
public sealed class SafetySensorAlertsIntegrationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly CommandCounter commands = new();
    private readonly TestClock clock = new(T0);
    private readonly FakeConfigView<DeviceState> devices = new();
    private readonly FakeConfigView<OpenAlertState> openAlerts = new();
    private readonly FakeConfigView<PluginConfig> plugins = new();

    [Fact]
    public async Task An_outage_is_alerted_after_ten_minutes_and_the_alert_clears_when_the_sensor_returns()
    {
        var name = $"safety_sensors_{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        var instanceId = Guid.NewGuid();
        var room = new Room(Guid.NewGuid(), SeedIds.HomeId, "Hall", 1, "home", T0);
        seed.Rooms.Add(room);
        var sensor = LogicalDeviceTestBuilder.AddLogicalDevice(
            seed, Guid.NewGuid(), "smoke-1", "Smoke", "SmokeCoDetector", room.Id, DeviceAvailability.Online, T0, instanceId);
        await seed.SaveChangesAsync();
        var sourceId = sensor.Sources.Single().Id;
        var views = new DeviceIngestViewCache(
            async (id, ct) =>
            {
                await using var context = Counted(name);
                return await DeviceIngestView.LoadAsync(context, id, ct);
            },
            clock, devices);
        var alerts = new SafetySensorAlerts(devices, openAlerts, plugins, views, clock);
        await using var alertDb = Counted(name);
        var registry = new EfAlertRegistry(alertDb, Substitute.For<IAlertChangeNotifier>());

        async Task PassAsync()
        {
            await LoadStateAsync(seed);
            await alerts.RunAsync(registry, CancellationToken.None);
        }

        await PassAsync();
        var idle = commands.Total;
        await PassAsync();
        commands.Total.Should().Be(idle, "nothing changed, so the pass asks the database nothing");

        await OutageAsync(name, instanceId, views);
        await PassAsync();
        clock.UtcNow = T0.AddMinutes(1).Add(SafetySensorAlerts.Grace);
        await PassAsync();
        await PassAsync();

        var raised = await seed.AlertRows.AsNoTracking().SingleAsync();
        raised.Message.Should().Be("'Smoke' (Hall) is unreachable, so it cannot warn you about smoke or carbon monoxide.");
        var occurrence = raised.Occurrence;

        room.UpdateMetadata("Kitchen", 1, "home");
        await seed.SaveChangesAsync();
        await PassAsync();

        var renamed = await seed.AlertRows.AsNoTracking().SingleAsync();
        renamed.Message.Should().Contain("(Kitchen)");
        renamed.Occurrence.Should().Be(occurrence);

        await using (var db = TestDbContextFactory.Create(name, ensureFresh: false))
        {
            var returned = await db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == sensor.Id);
            returned.RecordSourceHealth(sourceId, SourceHealth.Online, clock.UtcNow);
            await db.SaveChangesAsync();
        }
        views.Evict([sensor.Id], []);
        await PassAsync();

        (await seed.AlertRows.AsNoTracking().SingleAsync()).State.Should().Be(Reeve.Domain.Alerts.AlertState.Resolved);
    }

    private async Task LoadStateAsync(ReeveDbContext db)
    {
        devices.Publish(DeviceState.Load(await DeviceStateLoader.LoadAsync(db, CancellationToken.None), devices.TryGet()));
        openAlerts.Publish(AlertsConfigGroup.Build(await AlertsConfigGroup.LoadAsync(db, CancellationToken.None)));
        var instances = await db.PluginInstances.AsNoTracking()
            .Select(instance => new { instance.Id, instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision, instance.DisplayName })
            .ToListAsync();
        plugins.Publish(new PluginConfig(
            1,
            PluginInstanceState.Build(instances.Select(row => (row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision, row.DisplayName)), null),
            null!, null!, null!, null!));
    }

    private async Task OutageAsync(string name, Guid instanceId, DeviceIngestViewCache views)
    {
        await using var db = TestDbContextFactory.Create(name, ensureFresh: false, interceptors:
        [
            new ChangeInterceptor(() => FollowedBy(views), NullLogger<ChangeInterceptor>.Instance),
        ]);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var outage = new PluginInstanceOutage(
            db, GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal), clock,
            Substitute.For<ILogicalDeviceRealtimeNotifier>(), Substitute.For<IDeviceRealtimeNotifier>(),
            Options.Create(new AutomationFreshnessOptions()), new FakeLiveDeviceStates(), new RecordingSourceSwitches(),
            NullLogger<PluginInstanceOutage>.Instance);
        clock.UtcNow = T0.AddMinutes(1);
        (await outage.RecordSessionAbsentAsync(instanceId, clock.UtcNow, CancellationToken.None)).Should().ContainSingle();
    }

    private static ChangeChannel FollowedBy(DeviceIngestViewCache views) => new(
        [], [new DeviceIngestViewFollower(() => views)], [], [], new FakeClusterBus(), TimeProvider.System, NullLogger<ChangeChannel>.Instance);

    private ReeveDbContext Counted(string name) => TestDbContextFactory.Create(name, ensureFresh: false, interceptors: [commands]);
}
