using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkFreshnessTests
{
    private static readonly DateTimeOffset At = new(2026, 6, 8, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Published_snapshot_carries_canonical_LastUpdateUtc_as_source_timestamp()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-fresh", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var capturedSnapshots = new ConcurrentBag<DeviceStateSnapshot>();
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        feed.Subscribe((s, _) => { capturedSnapshots.Add(s); return Task.CompletedTask; });

        await using var sink = CreateSink(provider, instanceId, clock, notifier, feed);

        var observedAt = clock.UtcNow.AddSeconds(-90);
        await sink.DeviceCapabilitiesChangedAsync("light-fresh", BuildLightDescriptor(), CancellationToken.None);
        var canonical = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-fresh", "Lamp", Online: true, LastUpdateUtc: observedAt,
            IsOn: true, Brightness: 50, ColorTemperature: 4000);
        await sink.DeviceStateChangedAsync("light-fresh", canonical, """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var snapshot = capturedSnapshots.Should().ContainSingle(s => s.LogicalDeviceId == deviceId).Subject;
        snapshot.SourceTimestampUtc.Should().Be(observedAt,
            "the snapshot must carry the canonical LastUpdateUtc as the source observed-at time");
        snapshot.CapturedAtUtc.Should().Be(clock.UtcNow,
            "CapturedAtUtc stays the framework ingestion time, distinct from the source timestamp");
    }

    [Fact]
    public async Task Published_snapshot_source_timestamp_is_null_when_update_has_no_canonical_state()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "raw-sensor", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var capturedSnapshots = new ConcurrentBag<DeviceStateSnapshot>();
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        feed.Subscribe((s, _) => { capturedSnapshots.Add(s); return Task.CompletedTask; });

        await using var sink = CreateSink(provider, instanceId, clock, notifier, feed);

        await sink.DeviceStateChangedAsync("raw-sensor", """{"temperature":21.5}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var snapshot = capturedSnapshots.Should().ContainSingle(s => s.LogicalDeviceId == deviceId).Subject;
        snapshot.SourceTimestampUtc.Should().BeNull(
            "an update with no canonical state reports no source observed-at time");
    }

    [Fact]
    public async Task Freshness_of_an_actuator_ignores_an_old_source_time_while_it_is_online()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-quiet", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("light-quiet", BuildLightDescriptor(), CancellationToken.None);
        var canonical = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-quiet", "Lamp", Online: true, LastUpdateUtc: clock.UtcNow.AddDays(-1),
            IsOn: true, Brightness: 50, ColorTemperature: 4000);
        await sink.DeviceStateChangedAsync("light-quiet", canonical, """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var statePush = captured.Should().ContainSingle(e => e.DeviceId == deviceId && e.CanonicalState != null).Subject;
        statePush.Freshness.Should().Be("fresh",
            "an online actuator is never stale for being quiet: it has no silence window");
    }

    [Fact]
    public async Task Freshness_of_a_sensor_heard_now_is_fresh_however_old_its_source_time_is()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-stale", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("sensor-stale",
            CanonicalAvailability.For(DeviceType.Sensor).Number("sensor.temperature", controllable: false).Build(),
            CancellationToken.None);
        var canonical = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-stale", "Probe", Online: true, LastUpdateUtc: clock.UtcNow.AddHours(-2),
            Temperature: 20.5);
        await sink.DeviceStateChangedAsync("sensor-stale", canonical, """{"temperature":20.5}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var statePush = captured.Should().ContainSingle(e => e.DeviceId == deviceId && e.CanonicalState != null).Subject;
        statePush.Freshness.Should().Be("fresh",
            "the label follows the last-heard time, as the read of the same device does");
    }

    [Fact]
    public async Task Freshness_is_fresh_when_source_time_is_recent()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-recent", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow.AddMinutes(-10), instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("light-recent", BuildLightDescriptor(), CancellationToken.None);
        var canonical = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-recent", "Lamp", Online: true, LastUpdateUtc: clock.UtcNow,
            IsOn: true, Brightness: 50, ColorTemperature: 4000);
        await sink.DeviceStateChangedAsync("light-recent", canonical, """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var statePush = captured.Should().ContainSingle(e => e.DeviceId == deviceId && e.CanonicalState != null).Subject;
        statePush.Freshness.Should().Be("fresh",
            "a recent source observed-at time yields fresh even though the device's UpdatedAtUtc is 10 min old");
    }

    [Fact]
    public async Task Freshness_is_fresh_for_a_heartbeat_with_no_source_time_even_when_UpdatedAtUtc_is_old()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-heartbeat", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow.AddMinutes(-10), instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("light-heartbeat", BuildLightDescriptor(), CancellationToken.None);
        var canonical = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-heartbeat", "Lamp", Online: true, LastUpdateUtc: null,
            IsOn: true, Brightness: 50, ColorTemperature: 4000);
        await sink.DeviceStateChangedAsync("light-heartbeat", canonical, """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var statePush = captured.Should().ContainSingle(e => e.DeviceId == deviceId && e.CanonicalState != null).Subject;
        statePush.Freshness.Should().Be("fresh",
            "a heartbeat re-publish was just ingested at `now`, so the device is fresh regardless of the stale UpdatedAtUtc");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(3600, true)]
    public async Task A_descriptor_push_calls_a_quiet_gas_detector_silent_only_with_its_own_window(int? windowSeconds, bool silent)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "gas-quiet", "Gas", "GasDetector", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        device.SetFreshnessTtlSecondsOverride(windowSeconds, clock.UtcNow);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        var descriptor = CanonicalAvailability.For(DeviceType.GasDetector)
            .Toggle("gasdetector.gasDetected", controllable: false)
            .Build();
        await sink.DeviceCapabilitiesChangedAsync("gas-quiet", descriptor, CancellationToken.None);
        await sink.DeviceStateChangedAsync("gas-quiet", """{"gas":false}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        clock.UtcNow = At.AddHours(25);
        captured.Clear();
        var redeclared = CanonicalAvailability.For(DeviceType.GasDetector)
            .Toggle("gasdetector.gasDetected", controllable: false)
            .Toggle("gasdetector.faultDetected", controllable: false)
            .Build();
        await sink.DeviceCapabilitiesChangedAsync("gas-quiet", redeclared, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        captured.Should().Contain(e => e.DeviceId == deviceId)
            .Which.Silent.Should().Be(silent);
    }

    private static CanonicalContracts.CapabilityAvailabilityDescriptor BuildLightDescriptor() =>
        CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Number("light.colorTemperature", controllable: true)
            .Build();

    private static InfrastructureDeviceEventSink CreateSink(
        ServiceProvider provider, Guid instanceId, TestClock clock, IDeviceRealtimeNotifier notifier,
        InfrastructureDeviceStateFeed? feed = null)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            feed ?? new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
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
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(clock.UtcNow));
        services.AddSingleton(notifier);
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        services.AddSingleton<TelemetryLastValues>();
        return services.BuildServiceProvider();
    }
}
