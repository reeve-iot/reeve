using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Utility;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAbstractions;
using AwesomeAssertions;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkMultiInstanceTests
{
    public InfrastructureDeviceEventSinkMultiInstanceTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 6, 22, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Overlapping_batches_of_two_sinks_on_one_replica_keep_every_sample()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var lockProvider = new SharedMutexes(Guid.NewGuid().ToString("N"));
        await using var provider = CreateProvider(db, clock, notifier, lockProvider);

        var instanceA = Guid.NewGuid();
        var instanceB = Guid.NewGuid();
        db.SeedPluginInstance(instanceA);
        db.SeedPluginInstance(instanceB);
        var deviceA = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceA, "sensor-overlap-a", "Probe A", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceA);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceB, "sensor-overlap-b", "Probe B", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceB);
        db.SaveChanges();

        var aInPush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        notifier.NotifyDeviceStateChangedAsync(Arg.Is<DeviceStateChangedEvent>(e => e.DeviceId == deviceA), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                aInPush.TrySetResult();
                return releaseA.Task;
            });

        await using var sinkA = CreateSink(provider, instanceA, clock, notifier);
        await using var sinkB = CreateSink(provider, instanceB, clock, notifier);

        await sinkA.DeviceStateChangedAsync("sensor-overlap-a", """{"temperature":21.5}""", CancellationToken.None);
        await aInPush.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await sinkB.DeviceStateChangedAsync("sensor-overlap-b", """{"temperature":19.0}""", CancellationToken.None);
        await sinkB.WaitForSinkFlushAsync();
        releaseA.TrySetResult();
        await sinkA.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        (await db.TelemetrySamples.CountAsync(t => t.LogicalDeviceId == deviceB))
            .Should().Be(1, "a batch overlapping another sink's batch on the same replica must still store its reading");
        (await db.TelemetrySamples.CountAsync(t => t.LogicalDeviceId == deviceA))
            .Should().Be(1, "the batch that was held open stores its own reading too");
    }

    [Fact]
    public async Task One_source_timed_reading_ingested_by_two_replicas_is_stored_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddMilliseconds(1_700));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var replicaAServices = CreateProvider(db, clockA, notifier, lockProvider: null);
        await using var replicaBServices = CreateProvider(db, clockB, notifier, lockProvider: null);
        var (instanceId, deviceId) = SeedSensor(db, "sensor-twice", clockA);
        var observed = At.AddSeconds(-3);

        await using (var replicaA = CreateSink(replicaAServices, instanceId, clockA, notifier))
        await using (var replicaB = CreateSink(replicaBServices, instanceId, clockB, notifier))
        {
            await DeclareTemperatureAsync(replicaA, "sensor-twice");
            await replicaA.DeviceStateChangedAsync("sensor-twice", Sensor("sensor-twice", 21.5, observed), """{"temperature":21.5}""", CancellationToken.None);
            await replicaB.DeviceStateChangedAsync("sensor-twice", Sensor("sensor-twice", 21.5, observed), """{"temperature":21.5}""", CancellationToken.None);
            await replicaA.WaitForSinkFlushAsync();
            await replicaB.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var rows = await db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId).ToListAsync();
        rows.Should().ContainSingle("every replica that hears one reading must converge on one row");
        rows[0].RecordedAtUtc.Should().Be(observed, "the device's own observation time is what the replicas agree on");
        rows[0].NumericValue.Should().Be(21.5);
    }

    [Fact]
    public async Task A_raw_reading_with_a_source_time_ingested_by_two_replicas_is_stored_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddMilliseconds(900));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var replicaAServices = CreateProvider(db, clockA, notifier, lockProvider: null);
        await using var replicaBServices = CreateProvider(db, clockB, notifier, lockProvider: null);
        var (instanceId, deviceId) = SeedSensor(db, "sensor-raw-twice", clockA);
        var observed = At.AddSeconds(-2);

        await using (var replicaA = CreateSink(replicaAServices, instanceId, clockA, notifier))
        await using (var replicaB = CreateSink(replicaBServices, instanceId, clockB, notifier))
        {
            foreach (var replica in new[] { replicaA, replicaB })
            {
                await ((ISourceTimedDeviceStateSink)replica).DeviceStateChangedAsync(
                    "sensor-raw-twice", """{"temperature":21.5,"online":true,"mode":"eco"}""", observed, CancellationToken.None);
            }
            await replicaA.WaitForSinkFlushAsync();
            await replicaB.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var rows = await db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId).ToListAsync();
        rows.Select(r => r.MetricName).Should().BeEquivalentTo(["temperature", "online", "mode"],
            "a number, a flag and a label reading each land once however many replicas deliver them");
        rows.Should().NotBeEmpty().And.OnlyContain(r => r.RecordedAtUtc == observed);
    }

    [Fact]
    public async Task A_different_value_at_the_same_instant_is_a_second_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddMilliseconds(400));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var replicaAServices = CreateProvider(db, clockA, notifier, lockProvider: null);
        await using var replicaBServices = CreateProvider(db, clockB, notifier, lockProvider: null);
        var (instanceId, deviceId) = SeedSensor(db, "sensor-two-values", clockA);
        var observed = At.AddSeconds(-1);

        await using (var replicaA = CreateSink(replicaAServices, instanceId, clockA, notifier))
        await using (var replicaB = CreateSink(replicaBServices, instanceId, clockB, notifier))
        {
            await DeclareTemperatureAsync(replicaA, "sensor-two-values");
            await replicaA.DeviceStateChangedAsync("sensor-two-values", Sensor("sensor-two-values", 21.5, observed), """{"temperature":21.5}""", CancellationToken.None);
            await replicaB.DeviceStateChangedAsync("sensor-two-values", Sensor("sensor-two-values", 22.0, observed), """{"temperature":22.0}""", CancellationToken.None);
            await replicaA.WaitForSinkFlushAsync();
            await replicaB.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        (await db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId).Select(t => t.NumericValue).ToListAsync())
            .Should().BeEquivalentTo([21.5d, 22.0d], "two different values are two readings even at one instant");
    }

    [Theory]
    [InlineData(-3 * 3600)]
    [InlineData(2 * 3600)]
    [InlineData(150)]
    public async Task A_source_time_outside_the_plausible_window_is_recorded_at_capture_time(int offsetSeconds)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var services = CreateProvider(db, clock, notifier, lockProvider: null);
        var (instanceId, deviceId) = SeedSensor(db, "sensor-skewed", clock);

        await using (var sink = CreateSink(services, instanceId, clock, notifier))
        {
            await DeclareTemperatureAsync(sink, "sensor-skewed");
            await sink.DeviceStateChangedAsync(
                "sensor-skewed", Sensor("sensor-skewed", 20.0, At.AddSeconds(offsetSeconds)), """{"temperature":20.0}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var row = await db.TelemetrySamples.SingleAsync(t => t.LogicalDeviceId == deviceId);
        row.RecordedAtUtc.Should().Be(At, "a bridge clock hours off would otherwise shift the reading into another billing period");
    }

    [Fact]
    public async Task Consumption_over_a_duplicated_delivery_equals_a_single_delivery()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddSeconds(1));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var replicaAServices = CreateProvider(db, clockA, notifier, lockProvider: null);
        await using var replicaBServices = CreateProvider(db, clockB, notifier, lockProvider: null);
        var (instanceId, deviceId) = SeedSensor(db, "meter-delta", clockA);
        (double Value, DateTimeOffset Observed)[] readings = [(5, At.AddSeconds(-30)), (7, At.AddSeconds(-20)), (3, At.AddSeconds(-10))];

        await using (var replicaA = CreateSink(replicaAServices, instanceId, clockA, notifier))
        await using (var replicaB = CreateSink(replicaBServices, instanceId, clockB, notifier))
        {
            foreach (var replica in new[] { replicaA, replicaB })
            {
                foreach (var (value, observed) in readings)
                {
                    await ((ISourceTimedDeviceStateSink)replica).DeviceStateChangedAsync(
                        "meter-delta", $$"""{"delta":{{value}}}""", observed, CancellationToken.None);
                    await replica.WaitForSinkFlushAsync();
                }
            }
        }

        db.ChangeTracker.Clear();
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, deviceId, "delta", "kWh",
            Domain.Entities.MeasurementKind.DeltaUsage, null, null, true, null, At);
        var usage = await new ConsumptionCalculationService(db)
            .CalculateAsync(meter, At.AddMinutes(-5), At.AddMinutes(5), CancellationToken.None);
        usage.RawValue.Should().Be(15, "each reading counts once however many replicas delivered it");
    }

    [Fact]
    public async Task Concurrent_discovery_of_the_same_source_does_not_violate_the_capability_unique_index()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier, lockProvider: null);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "0xcap-race", "Race Light", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var discovered = new DiscoveredLightDevice(
            "0xcap-race",
            "Race Light",
            "race_light",
            new DiscoveredToggleFeature("state", "State", true),
            new DiscoveredNumericFeature("brightness", "Brightness", true, 0, 255));

        await using var replicaA = CreateSink(provider, instanceId, clock, notifier);
        await using var replicaB = CreateSink(provider, instanceId, clock, notifier);

        await replicaA.DeviceDiscoveredAsync(discovered, CancellationToken.None);

        var act = async () => await Task.WhenAll(
            replicaA.DeviceDiscoveredAsync(discovered, CancellationToken.None),
            replicaB.DeviceDiscoveredAsync(discovered, CancellationToken.None));
        await act.Should().NotThrowAsync("the capability upsert must be cross-replica idempotent, not a read-then-insert race");

        db.ChangeTracker.Clear();
        var keys = await db.DeviceCapabilities
            .Where(c => c.LogicalDeviceId == deviceId)
            .Select(c => c.CapabilityKey)
            .ToListAsync();
        keys.Should().BeEquivalentTo(["light.isOn", "light.brightness"],
            "concurrent discovery converges on one row per (logical_device_id, CapabilityKey), never a duplicate");
    }

    private static (Guid InstanceId, Guid DeviceId) SeedSensor(ReeveDbContext db, string externalId, TestClock clock)
    {
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, externalId, "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();
        return (instanceId, deviceId);
    }

    private static Task DeclareTemperatureAsync(InfrastructureDeviceEventSink sink, string externalId) =>
        sink.DeviceCapabilitiesChangedAsync(externalId,
            CanonicalAvailability.For(CanonicalDeviceType.Sensor).Number("sensor.temperature", controllable: false).Build(),
            CancellationToken.None);

    private static CanonicalContracts.SensorDevice Sensor(string externalId, double temperature, DateTimeOffset observed) =>
        new(Guid.NewGuid(), externalId, "Probe", Online: true, LastUpdateUtc: observed, Temperature: temperature);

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

    private static ServiceProvider CreateProvider(
        ReeveDbContext dbContext,
        TestClock clock,
        IDeviceRealtimeNotifier notifier,
        IClusterMutexProvider? lockProvider)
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
        services.AddSingleton<Reeve.Application.Devices.IDeviceRealtimeNotifier, Reeve.Infrastructure.Devices.NoOpDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        if (lockProvider is not null)
        {
            services.AddSingleton(lockProvider);
        }
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }
}
