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
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkCanonicalStateTests
{
    public InfrastructureDeviceEventSinkCanonicalStateTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 6, 4, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Canonical_state_push_delivers_kelvin_value_and_descriptor_over_signalr()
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
            db, deviceId, "light-1", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("light-1", BuildLightDescriptor(), CancellationToken.None);
        var canonical = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-1", "Lamp", Online: true, LastUpdateUtc: clock.UtcNow,
            IsOn: false, Brightness: null, ColorTemperature: 4000);
        await sink.DeviceStateChangedAsync("light-1", canonical, """{"state":"OFF"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var statePush = captured.Should().ContainSingle(e => e.DeviceId == deviceId && e.CanonicalState != null).Subject;
        statePush.CanonicalState!.Should().ContainKey("light.colorTemperature");
        statePush.CanonicalState["light.colorTemperature"].Should().NotBeNull();
        statePush.CanonicalState["light.colorTemperature"]!.Number.Should().Be(4000, "the pushed value is canonical kelvin");
        statePush.CanonicalState.Should().ContainKey("light.brightness");
        statePush.CanonicalState["light.brightness"].Should().BeNull("brightness is present (descriptor) but has no value while off");
        statePush.AvailabilityDescriptor.Should().NotBeNull("the descriptor is delivered alongside the canonical state");
        statePush.AvailabilityDescriptor!.DeviceType.Should().Be(DeviceType.Light);
    }

    [Fact]
    public async Task Device_contract_surfaces_the_canonical_value_map()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-2", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var user = CreateHouseholdMember(db, clock.UtcNow);
        db.SaveChanges();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("light-2", BuildLightDescriptor(), CancellationToken.None);
            var canonical = new CanonicalContracts.LightDevice(
                Guid.NewGuid(), "light-2", "Lamp", Online: true, LastUpdateUtc: clock.UtcNow,
                IsOn: false, Brightness: null, ColorTemperature: 4000);
            await sink.DeviceStateChangedAsync("light-2", canonical, """{"state":"OFF"}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var service = CreateDeviceService(db, clock);
        var detail = await service.GetTypedDeviceAsync(user.Id, deviceId);

        detail.CanonicalState.Should().NotBeNull("a canonicalised device surfaces its canonical value map");
        detail.CanonicalState!["light.colorTemperature"]!.Number.Should().Be(4000);
        detail.CanonicalState.Should().ContainKey("light.brightness");
        detail.CanonicalState["light.brightness"].Should().BeNull("present per the descriptor, but no value while off");
        detail.AvailabilityDescriptor!.Capabilities.Should().Contain(c => c.Key == "light.brightness",
            "the descriptor still lists brightness despite the null value");
    }

    [Fact]
    public async Task Device_with_no_canonical_state_surfaces_a_null_map()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-raw", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var user = CreateHouseholdMember(db, clock.UtcNow);
        db.SaveChanges();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceStateChangedAsync("sensor-raw", """{"temperature":21.5}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var service = CreateDeviceService(db, clock);
        var detail = await service.GetTypedDeviceAsync(user.Id, deviceId);

        detail.CanonicalState.Should().BeNull("a device on the raw path has no canonical state");
    }

    [Fact]
    public async Task Canonical_state_writes_telemetry_in_canonical_units_keyed_by_canonical_metric()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var outletId = Guid.NewGuid();
        var sensorId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, outletId, "outlet-1", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, sensorId, "sensor-1", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("outlet-1",
                CanonicalAvailability.For(DeviceType.Outlet).Number("outlet.power.energy", controllable: false).Build(),
                CancellationToken.None);
            await sink.DeviceCapabilitiesChangedAsync("sensor-1",
                CanonicalAvailability.For(DeviceType.Sensor).Number("sensor.temperature", controllable: false).Build(),
                CancellationToken.None);

            var outlet = new CanonicalContracts.OutletDevice(
                Guid.NewGuid(), "outlet-1", "Plug", Online: true, LastUpdateUtc: clock.UtcNow,
                Channels: Array.Empty<CanonicalContracts.OutletChannel>(),
                Power: new CanonicalContracts.PowerSpec(Energy: 5000));
            await sink.DeviceStateChangedAsync("outlet-1", outlet, """{"energy":5}""", CancellationToken.None);

            var sensor = new CanonicalContracts.SensorDevice(
                Guid.NewGuid(), "sensor-1", "Probe", Online: true, LastUpdateUtc: clock.UtcNow,
                Temperature: 20.5);
            await sink.DeviceStateChangedAsync("sensor-1", sensor, """{"temperature":20.5}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var energyRow = db.TelemetrySamples.Single(t => t.LogicalDeviceId == outletId && t.MetricName == "outlet.power.energy");
        energyRow.NumericValue.Should().Be(5000, "the canonical value is watt-hours, already converted upstream (not 5 kWh)");
        energyRow.Unit.Should().Be("watt_hour", "the unit is the canonical unit, not the vendor kWh");

        var tempRow = db.TelemetrySamples.Single(t => t.LogicalDeviceId == sensorId && t.MetricName == "sensor.temperature");
        tempRow.NumericValue.Should().Be(20.5);
        tempRow.Unit.Should().Be("celsius");

        db.TelemetrySamples.Where(t => t.LogicalDeviceId == outletId)
            .Select(t => t.MetricName).ToList()
            .Should().NotContain("energy", "the canonical path must not also write the raw vendor-keyed metric");
    }

    [Fact]
    public async Task Unchanged_canonical_value_re_reported_at_the_same_instant_appends_no_second_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var outletId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, outletId, "outlet-dedup", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        CanonicalContracts.OutletDevice Report(double energy) => new(
            Guid.NewGuid(), "outlet-dedup", "Plug", Online: true, LastUpdateUtc: clock.UtcNow,
            Channels: Array.Empty<CanonicalContracts.OutletChannel>(),
            Power: new CanonicalContracts.PowerSpec(Energy: energy));

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("outlet-dedup",
                CanonicalAvailability.For(DeviceType.Outlet).Number("outlet.power.energy", controllable: false).Build(),
                CancellationToken.None);

            await sink.DeviceStateChangedAsync("outlet-dedup", Report(10_000), """{"energy":10}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            await sink.DeviceStateChangedAsync("outlet-dedup", Report(10_000), """{"energy":10}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            await sink.DeviceStateChangedAsync("outlet-dedup", Report(10_000), """{"energy":10}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var rows = await db.TelemetrySamples
            .Where(t => t.LogicalDeviceId == outletId && t.MetricName == "outlet.power.energy")
            .ToListAsync();
        rows.Should().ContainSingle(
            "three reports of the SAME value are one reading; appending a row per report triples every DeltaUsage sum");
        rows[0].NumericValue.Should().Be(10_000);
    }

    [Fact]
    public async Task Unchanged_canonical_value_repeated_inside_one_batch_appends_no_second_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var outletId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, outletId, "outlet-batch", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        CanonicalContracts.OutletDevice Report() => new(
            Guid.NewGuid(), "outlet-batch", "Plug", Online: true, LastUpdateUtc: clock.UtcNow,
            Channels: Array.Empty<CanonicalContracts.OutletChannel>(),
            Power: new CanonicalContracts.PowerSpec(Energy: 10_000));

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("outlet-batch",
                CanonicalAvailability.For(DeviceType.Outlet).Number("outlet.power.energy", controllable: false).Build(),
                CancellationToken.None);

            await sink.DeviceStateChangedAsync("outlet-batch", Report(), """{"energy":10}""", CancellationToken.None);
            await sink.DeviceStateChangedAsync("outlet-batch", Report(), """{"energy":10}""", CancellationToken.None);
            await sink.DeviceStateChangedAsync("outlet-batch", Report(), """{"energy":10}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var rows = await db.TelemetrySamples
            .Where(t => t.LogicalDeviceId == outletId && t.MetricName == "outlet.power.energy")
            .ToListAsync();
        rows.Should().ContainSingle(
            "repeats of one value coalesced into a single batch are still one reading");
    }

    [Fact]
    public async Task A_changed_canonical_value_at_the_same_instant_still_appends_a_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var outletId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, outletId, "outlet-change", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        CanonicalContracts.OutletDevice Report(double energy) => new(
            Guid.NewGuid(), "outlet-change", "Plug", Online: true, LastUpdateUtc: clock.UtcNow,
            Channels: Array.Empty<CanonicalContracts.OutletChannel>(),
            Power: new CanonicalContracts.PowerSpec(Energy: energy));

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("outlet-change",
                CanonicalAvailability.For(DeviceType.Outlet).Number("outlet.power.energy", controllable: false).Build(),
                CancellationToken.None);

            await sink.DeviceStateChangedAsync("outlet-change", Report(10_000), """{"energy":10}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            await sink.DeviceStateChangedAsync("outlet-change", Report(12_500), """{"energy":12.5}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var values = await db.TelemetrySamples
            .Where(t => t.LogicalDeviceId == outletId && t.MetricName == "outlet.power.energy")
            .Select(t => t.NumericValue)
            .ToListAsync();
        values.Should().BeEquivalentTo([10_000d, 12_500d],
            "a changed value is a new reading even when the ingestion clock has not moved");
    }

    [Fact]
    public async Task Raw_device_with_no_canonical_state_still_writes_raw_telemetry()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-raw", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceStateChangedAsync("sensor-raw", """{"temperature":21.5}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var row = db.TelemetrySamples.Single(t => t.LogicalDeviceId == deviceId && t.MetricName == "temperature");
        row.NumericValue.Should().Be(21.5);
        row.Unit.Should().Be("°C", "the raw path keeps its vendor unit from MetricUnits");
    }

    [Fact]
    public async Task Raw_state_writes_one_sample_per_scalar_member_under_its_normalised_name()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-mixed", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        await db.SaveChangesAsync();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceStateChangedAsync("sensor-mixed",
                """{" LinkQuality ":87,"Humidity":40.5,"Window Open":true,"tamper":false,"mode":" auto ","blank":"  ","nested":{"a":1},"list":[1],"nothing":null}""",
                CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var rows = await db.TelemetrySamples
            .Where(t => t.LogicalDeviceId == deviceId)
            .Select(t => new { t.MetricName, t.NumericValue, t.TextValue, t.BoolValue, t.Unit })
            .ToListAsync();
        rows.Should().BeEquivalentTo(new[]
        {
            new { MetricName = "linkquality", NumericValue = (double?)87, TextValue = (string?)null, BoolValue = (bool?)null, Unit = (string?)"lqi" },
            new { MetricName = "humidity", NumericValue = (double?)40.5, TextValue = (string?)null, BoolValue = (bool?)null, Unit = (string?)"%" },
            new { MetricName = "window_open", NumericValue = (double?)null, TextValue = (string?)null, BoolValue = (bool?)true, Unit = (string?)null },
            new { MetricName = "tamper", NumericValue = (double?)null, TextValue = (string?)null, BoolValue = (bool?)false, Unit = (string?)null },
            new { MetricName = "mode", NumericValue = (double?)null, TextValue = (string?)"auto", BoolValue = (bool?)null, Unit = (string?)null },
        }, "a scalar member becomes a sample under its trimmed, lower-cased, underscored name; blanks, objects, arrays and nulls do not");
    }

    [Fact]
    public async Task Older_source_time_does_not_overwrite_newer_current_state_but_newer_does()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-mono", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var tOlder = At.AddMinutes(-1);
        var tNewer = At;
        var tNewest = At.AddMinutes(10);

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("light-mono", BuildLightDescriptor(), CancellationToken.None);

            await sink.DeviceStateChangedAsync("light-mono",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-mono", "Lamp",
                    Online: true, LastUpdateUtc: tNewer, IsOn: true, Brightness: null, ColorTemperature: 4000),
                """{"color_temp_k":4000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();

            await sink.DeviceStateChangedAsync("light-mono",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-mono", "Lamp",
                    Online: true, LastUpdateUtc: tOlder, IsOn: true, Brightness: null, ColorTemperature: 3000),
                """{"color_temp_k":3000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var afterOlder = await LoadSingleSourceCurrentStateAsync(db, deviceId);
        afterOlder.RawPayloadJson!.RootElement.GetProperty("color_temp_k").GetInt32().Should().Be(4000,
            "an older source-time state must not overwrite the newer persisted current-state");
        afterOlder.SourceObservedAtUtc.Should().Be(tNewer, "the stored source observed-at stays the newer value");
        afterOlder.StateVersion.Should().Be(1, "the rejected conditional upsert does not advance the version");

        clock.UtcNow = tNewest;
        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceStateChangedAsync("light-mono",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-mono", "Lamp",
                    Online: true, LastUpdateUtc: tNewest, IsOn: true, Brightness: null, ColorTemperature: 5000),
                """{"color_temp_k":5000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var afterNewest = await LoadSingleSourceCurrentStateAsync(db, deviceId);
        afterNewest.RawPayloadJson!.RootElement.GetProperty("color_temp_k").GetInt32().Should().Be(5000,
            "a strictly-newer source-time state applies");
        afterNewest.SourceObservedAtUtc.Should().Be(tNewest, "the stored source observed-at advances to the newest value");
        afterNewest.StateVersion.Should().Be(2, "each accepted update advances the persisted row version");
    }

    [Fact]
    public async Task A_source_time_far_ahead_of_the_host_clock_does_not_hold_back_the_next_report()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-ahead", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("light-ahead", BuildLightDescriptor(), CancellationToken.None);
            await sink.DeviceStateChangedAsync("light-ahead",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-ahead", "Lamp",
                    Online: true, LastUpdateUtc: At.AddYears(1), IsOn: true, Brightness: null, ColorTemperature: 4000),
                """{"color_temp_k":4000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();

            clock.UtcNow = At.AddMinutes(10);
            await sink.DeviceStateChangedAsync("light-ahead",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-ahead", "Lamp",
                    Online: true, LastUpdateUtc: At.AddMinutes(10), IsOn: true, Brightness: null, ColorTemperature: 5000),
                """{"color_temp_k":5000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var row = await LoadSingleSourceCurrentStateAsync(db, deviceId);
        row.RawPayloadJson!.RootElement.GetProperty("color_temp_k").GetInt32().Should().Be(5000,
            "a report a year ahead orders at most one window past its capture, so a correct later report still applies");
        row.StateVersion.Should().Be(2);
    }

    [Fact]
    public async Task State_version_is_database_owned_for_tracked_state_writes()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-version", "Lamp", "Light", null, DeviceAvailability.Online, At, instanceId);
        await db.SaveChangesAsync();
        var sourceId = await db.LogicalDevices.Where(device => device.Id == deviceId)
            .SelectMany(device => device.Sources).Select(source => source.Id).SingleAsync();
        var current = new DeviceCurrentState(sourceId, null, At, At, capabilityDescriptorJson: JsonDocument.Parse("{}"));
        db.DeviceCurrentStates.Add(current);
        await db.SaveChangesAsync();
        current.StateVersion.Should().Be(0, "declaring a descriptor has not reported a live state");

        current.UpdateCapabilityDescriptor(JsonDocument.Parse("{\"revision\":2}"), At.AddMilliseconds(1));
        await db.SaveChangesAsync();
        current.StateVersion.Should().Be(0, "a descriptor-only refresh does not report new device state");

        current.Update(JsonDocument.Parse("{\"value\":1}"), At.AddSeconds(1), At.AddSeconds(1));
        await db.SaveChangesAsync();
        current.StateVersion.Should().Be(0, "tracked state writes do not own the version column");

        await db.Database.ExecuteSqlAsync($"UPDATE core.device_current_states SET state_version = 9 WHERE device_source_id = {sourceId}");
        current.Update(JsonDocument.Parse("{\"value\":2}"), At.AddSeconds(2), At.AddSeconds(2));
        await db.SaveChangesAsync();
        var persisted = await db.DeviceCurrentStates.AsNoTracking().SingleAsync(state => state.DeviceSourceId == sourceId);
        persisted.StateVersion.Should().Be(9, "a stale tracked value cannot overwrite a version advanced by the state upsert");
    }

    [Fact]
    public async Task Older_source_time_from_a_separate_replica_sink_is_rejected_at_the_DB()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-xrep", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var tOlder = At.AddMinutes(-1);
        var tNewer = At;

        await using (var sinkA = CreateSink(provider, instanceId, clock, notifier))
        {
            await sinkA.DeviceCapabilitiesChangedAsync("light-xrep", BuildLightDescriptor(), CancellationToken.None);
            await sinkA.DeviceStateChangedAsync("light-xrep",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-xrep", "Lamp",
                    Online: true, LastUpdateUtc: tNewer, IsOn: true, Brightness: null, ColorTemperature: 4000),
                """{"color_temp_k":4000}""", CancellationToken.None);
            await sinkA.WaitForSinkFlushAsync();
        }

        await using (var sinkB = CreateSink(provider, instanceId, clock, notifier))
        {
            await sinkB.DeviceStateChangedAsync("light-xrep",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-xrep", "Lamp",
                    Online: true, LastUpdateUtc: tOlder, IsOn: true, Brightness: null, ColorTemperature: 3000),
                """{"color_temp_k":3000}""", CancellationToken.None);
            await sinkB.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var row = await LoadSingleSourceCurrentStateAsync(db, deviceId);
        row.RawPayloadJson!.RootElement.GetProperty("color_temp_k").GetInt32().Should().Be(4000,
            "the DB-conditional upsert rejects the older cross-replica write; the row keeps the newer value");
        row.SourceObservedAtUtc.Should().Be(tNewer, "the stored source observed-at stays the newer value");
        row.StateVersion.Should().Be(1, "a conditional miss returns no version and leaves the persisted version unchanged");
    }

    [Fact]
    public async Task Replicas_whose_clocks_differ_publish_one_report_from_a_clock_far_ahead_under_one_fire_key()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddSeconds(1));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clockA, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-ahead-xrep", "Lamp", "Light", null, DeviceAvailability.Online, clockA.UtcNow, instanceId);
        db.SaveChanges();

        var deviceClock = At.AddMinutes(10);
        var feedA = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        var feedB = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        var writesA = SubscribeToWrites(feedA);
        var writesB = SubscribeToWrites(feedB);

        await using (var sinkA = CreateSink(provider, instanceId, clockA, notifier, feedA))
        {
            await sinkA.DeviceCapabilitiesChangedAsync("light-ahead-xrep", BuildLightDescriptor(), CancellationToken.None);
            await sinkA.DeviceStateChangedAsync("light-ahead-xrep",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-ahead-xrep", "Lamp",
                    Online: true, LastUpdateUtc: deviceClock, IsOn: true, Brightness: null, ColorTemperature: 4000),
                """{"color_temp_k":4000}""", CancellationToken.None);
            await sinkA.WaitForSinkFlushAsync();
        }

        await using (var sinkB = CreateSink(provider, instanceId, clockB, notifier, feedB))
        {
            await sinkB.DeviceStateChangedAsync("light-ahead-xrep",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-ahead-xrep", "Lamp",
                    Online: true, LastUpdateUtc: deviceClock, IsOn: true, Brightness: null, ColorTemperature: 4000),
                """{"color_temp_k":4000}""", CancellationToken.None);
            await sinkB.WaitForSinkFlushAsync();
        }

        DeviceStateSnapshot fromA, fromB;
        lock (writesA) { fromA = writesA.Single(w => w.Snapshot.LogicalDeviceId == deviceId).Snapshot; }
        lock (writesB) { fromB = writesB.Single(w => w.Snapshot.LogicalDeviceId == deviceId).Snapshot; }
        fromA.SourceTimestampUtc.Should().Be(deviceClock, "the snapshot carries the time the device reported");
        FireDedupKey.ForState(fromB).Should().Be(FireDedupKey.ForState(fromA),
            "every replica names one report's fire by the device's time, not by its own clock");
    }

    [Fact]
    public async Task Null_source_time_update_fails_open_and_always_persists()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-failopen", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        await sink.DeviceCapabilitiesChangedAsync("light-failopen", BuildLightDescriptor(), CancellationToken.None);

        await sink.DeviceStateChangedAsync("light-failopen",
            new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-failopen", "Lamp",
                Online: true, LastUpdateUtc: At.AddMinutes(5), IsOn: true, Brightness: null, ColorTemperature: 4000),
            """{"color_temp_k":4000}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        await sink.DeviceStateChangedAsync("light-failopen", """{"color_temp_k":3000}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        var row = await LoadSingleSourceCurrentStateAsync(db, deviceId);
        row.RawPayloadJson!.RootElement.GetProperty("color_temp_k").GetInt32().Should().Be(3000,
            "a null-source-time (raw) update fails open and overwrites — it cannot be ordered");
        row.SourceObservedAtUtc.Should().BeNull("the null-source-time update reset the stored observed-at to null");
    }

    [Fact]
    public async Task Older_source_time_suppresses_state_value_publishes_but_newer_publishes()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var stateChangedEvents = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(stateChangedEvents.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        var feedSnapshots = new List<DeviceStateSnapshot>();
        var feedLock = new object();
        feed.Subscribe((snapshot, _) =>
        {
            lock (feedLock) { feedSnapshots.Add(snapshot); }
            return Task.CompletedTask;
        });

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-mono-pub", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var tOlder = At.AddMinutes(-1);
        var tNewer = At;
        var tNewest = At.AddMinutes(10);

        await using (var sink = CreateSink(provider, instanceId, clock, notifier, feed))
        {
            await sink.DeviceCapabilitiesChangedAsync("light-mono-pub", BuildLightDescriptor(), CancellationToken.None);

            await sink.DeviceStateChangedAsync("light-mono-pub",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-mono-pub", "Lamp",
                    Online: true, LastUpdateUtc: tNewer, IsOn: true, Brightness: null, ColorTemperature: 4000),
                """{"color_temp_k":4000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();

            await sink.DeviceStateChangedAsync("light-mono-pub",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-mono-pub", "Lamp",
                    Online: true, LastUpdateUtc: tOlder, IsOn: true, Brightness: null, ColorTemperature: 3000),
                """{"color_temp_k":3000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();

            clock.UtcNow = tNewest;
            await sink.DeviceStateChangedAsync("light-mono-pub",
                new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-mono-pub", "Lamp",
                    Online: true, LastUpdateUtc: tNewest, IsOn: true, Brightness: null, ColorTemperature: 5000),
                """{"color_temp_k":5000}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        List<DeviceStateSnapshot> snapshots;
        lock (feedLock) { snapshots = feedSnapshots.Where(s => s.LogicalDeviceId == deviceId).ToList(); }

        snapshots.Should().NotContain(s => s.SourceTimestampUtc == tOlder,
            "the older out-of-order canonical update must NOT publish a DeviceStateSnapshot to the state feed (it would spuriously fire StateChangeTriggerPlugin)");

        bool RaisedColorTemp(double kelvin) => stateChangedEvents.Any(e =>
            e.DeviceId == deviceId
            && e.CanonicalState != null
            && e.CanonicalState.TryGetValue("light.colorTemperature", out var v)
            && v?.Number == kelvin);

        RaisedColorTemp(3000).Should().BeFalse(
            "the older out-of-order canonical update must NOT raise the realtime state-changed event");

        snapshots.Should().Contain(s => s.SourceTimestampUtc == tNewer,
            "the first (newer) state publishes to the feed normally");
        snapshots.Should().Contain(s => s.SourceTimestampUtc == tNewest,
            "a strictly-newer state publishes to the feed");
        RaisedColorTemp(4000).Should().BeTrue("the first (newer) state raises the realtime event");
        RaisedColorTemp(5000).Should().BeTrue("a strictly-newer state raises the realtime event");
    }

    [Fact]
    public async Task A_published_snapshot_carries_the_write_and_the_state_the_upsert_replaced()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        var writes = SubscribeToWrites(feed);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-write", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier, feed))
        {
            await sink.DeviceCapabilitiesChangedAsync("light-write", BuildLightDescriptor(), CancellationToken.None);
            foreach (var isOn in new[] { false, true, true })
            {
                await sink.DeviceStateChangedAsync("light-write",
                    new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-write", "Lamp",
                        Online: true, LastUpdateUtc: At, IsOn: isOn),
                    """{"on":true}""", CancellationToken.None);
                await sink.WaitForSinkFlushAsync();
            }
        }

        List<DeviceStateWrite?> published;
        lock (writes) { published = writes.Where(w => w.Snapshot.LogicalDeviceId == deviceId).Select(w => w.Write).ToList(); }
        published.Select(w => w!.Version).Should().Equal(1, 2, 3);
        published[0]!.Replaced.Should().BeNull("the first report replaced no row");
        published[1]!.Replaced!("light.isOn").Should().Be((true, "false"));
        published[2]!.Replaced!("light.isOn").Should().Be((true, "true"),
            "an equal observed-at re-report is accepted and replaces the row it repeats");
    }

    [Fact]
    public async Task A_report_from_a_source_that_is_not_the_active_one_is_not_published_on_the_device_state_feed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        var writes = SubscribeToWrites(feed);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-primary", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var secondary = new DeviceSource(instanceId, "light-secondary", "Light", "1.0", clock.UtcNow);
        device.AttachSource(secondary, clock.UtcNow);
        device.RecordSourceHealth(secondary.Id, SourceHealth.Online, clock.UtcNow);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier, feed);
        await sink.DeviceCapabilitiesChangedAsync("light-primary", BuildLightDescriptor(), CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync("light-secondary", BuildLightDescriptor(), CancellationToken.None);

        await sink.DeviceStateChangedAsync("light-secondary",
            new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-secondary", "Lamp", Online: true, LastUpdateUtc: At, IsOn: true),
            """{"on":true}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        List<(DeviceStateSnapshot Snapshot, DeviceStateWrite? Write)> afterSecondary;
        lock (writes) { afterSecondary = writes.Where(w => w.Snapshot.LogicalDeviceId == deviceId).ToList(); }
        await notifier.Received().NotifyDeviceStateChangedAsync(
            Arg.Is<DeviceStateChangedEvent>(e => e.DeviceId == deviceId && e.DeviceSourceId == secondary.Id && e.SourceState.HasValue),
            Arg.Any<CancellationToken>());
        afterSecondary.Should().BeEmpty("only the active source speaks for the device-level state");

        await sink.DeviceStateChangedAsync("light-primary",
            new CanonicalContracts.LightDevice(Guid.NewGuid(), "light-primary", "Lamp", Online: true, LastUpdateUtc: At, IsOn: false),
            """{"on":false}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        List<(DeviceStateSnapshot Snapshot, DeviceStateWrite? Write)> afterPrimary;
        lock (writes) { afterPrimary = writes.Where(w => w.Snapshot.LogicalDeviceId == deviceId).Skip(afterSecondary.Count).ToList(); }
        afterPrimary.Should().ContainSingle().Which.Write.Should().NotBeNull("the active source's own report carries its write");
    }

    private static List<(DeviceStateSnapshot Snapshot, DeviceStateWrite? Write)> SubscribeToWrites(InfrastructureDeviceStateFeed feed)
    {
        var writes = new List<(DeviceStateSnapshot Snapshot, DeviceStateWrite? Write)>();
        ((IDeviceStateWriteFeed)feed).Subscribe((snapshot, write, _) =>
        {
            lock (writes) { writes.Add((snapshot, write)); }
            return Task.CompletedTask;
        });
        return writes;
    }

    [Fact]
    public async Task State_push_carries_the_per_gang_override_in_its_availability_descriptor()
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
            db, deviceId, "outlet-gang", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 0, "Kitchen Plug"));
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("outlet-gang",
            CanonicalAvailability.For(DeviceType.Outlet)
                .Channels("outlet.channels", controllable: true,
                    [new ChannelDeclaration(0, null, "Left"), new ChannelDeclaration(1, null, "Right")])
                .Build(),
            CancellationToken.None);
        var outlet = new CanonicalContracts.OutletDevice(
            Guid.NewGuid(), "outlet-gang", "Plug", Online: true, LastUpdateUtc: clock.UtcNow,
            Channels: [new CanonicalContracts.OutletChannel(0, IsOn: true), new CanonicalContracts.OutletChannel(1, IsOn: false)]);
        await sink.DeviceStateChangedAsync("outlet-gang", outlet, """{"state_l1":"ON","state_l2":"OFF"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var statePush = captured.Should().ContainSingle(e => e.DeviceId == deviceId && e.CanonicalState != null).Subject;
        var labels = statePush.AvailabilityDescriptor!.Capabilities.Single(c => c.Key == "outlet.channels").ChannelLabels!;
        labels.Single(l => l.Index == 0).Label.Should().Be("Kitchen Plug",
            "the state push's outbound descriptor must carry the operator's per-gang friendly name");
        labels.Single(l => l.Index == 1).Label.Should().Be("Right", "an un-overridden gang keeps the driver label");
    }

    [Fact]
    public async Task The_map_a_canonical_subscriber_receives_is_the_map_a_device_read_returns()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var lightId = Guid.NewGuid();
        var outletId = Guid.NewGuid();
        var sensorId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, lightId, "light-eq", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, outletId, "outlet-eq", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, sensorId, "sensor-eq", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var user = CreateHouseholdMember(db, clock.UtcNow);
        db.SaveChanges();

        var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        var received = new System.Collections.Concurrent.ConcurrentDictionary<Guid, IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>>();
        var stamps = new System.Collections.Concurrent.ConcurrentDictionary<Guid, InfrastructureTypedDeviceStateFeed.CanonicalStateStamp>();
        typedFeed.SubscribeCanonical((s, map, stamp, _) =>
        {
            received[s.LogicalDeviceId] = map;
            stamps[s.LogicalDeviceId] = stamp;
            return Task.CompletedTask;
        });

        await using (var sink = CreateSink(provider, instanceId, clock, notifier, typedFeed: typedFeed))
        {
            await sink.DeviceCapabilitiesChangedAsync("light-eq", BuildLightDescriptor(), CancellationToken.None);
            await sink.DeviceCapabilitiesChangedAsync("outlet-eq",
                CanonicalAvailability.For(DeviceType.Outlet).Number("outlet.power.energy", controllable: false).Build(),
                CancellationToken.None);
            await sink.DeviceCapabilitiesChangedAsync("sensor-eq",
                CanonicalAvailability.For(DeviceType.Sensor).Number("sensor.temperature", controllable: false).Build(),
                CancellationToken.None);

            await sink.DeviceStateChangedAsync("light-eq",
                new CanonicalContracts.LightDevice(
                    Guid.NewGuid(), "light-eq", "Lamp", Online: true, LastUpdateUtc: clock.UtcNow,
                    IsOn: true, Brightness: 40, ColorTemperature: 4000),
                """{"state":"ON"}""", CancellationToken.None);
            await sink.DeviceStateChangedAsync("outlet-eq",
                new CanonicalContracts.OutletDevice(
                    Guid.NewGuid(), "outlet-eq", "Plug", Online: true, LastUpdateUtc: clock.UtcNow,
                    Channels: Array.Empty<CanonicalContracts.OutletChannel>(),
                    Power: new CanonicalContracts.PowerSpec(Energy: 5000)),
                """{"energy":5}""", CancellationToken.None);
            await sink.DeviceStateChangedAsync("sensor-eq",
                new CanonicalContracts.SensorDevice(
                    Guid.NewGuid(), "sensor-eq", "Probe", Online: true, LastUpdateUtc: clock.UtcNow, Temperature: 20.5),
                """{"temperature":20.5}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var service = CreateDeviceService(db, clock);
        foreach (var id in new[] { lightId, outletId, sensorId })
        {
            var detail = await service.GetTypedDeviceAsync(user.Id, id);
            received.Should().ContainKey(id);
            detail.CanonicalState.Should().NotBeNull();
            received[id].Should().BeEquivalentTo(detail.CanonicalState);
        }
        var lightRow = await LoadSingleSourceCurrentStateAsync(db, lightId);
        stamps[lightId].Version.Should().Be(lightRow.StateVersion);
        stamps[lightId].SourceId.Should().Be(lightRow.DeviceSourceId);
    }

    private static async Task<DeviceCurrentState> LoadSingleSourceCurrentStateAsync(ReeveDbContext db, Guid deviceId)
    {
        var device = await db.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleAsync(d => d.Id == deviceId);
        return device.Sources.Single().CurrentState!;
    }

    private static CapabilityAvailabilityDescriptor BuildLightDescriptor() =>
        CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Number("light.colorTemperature", controllable: true)
            .Build();

    private static User CreateHouseholdMember(ReeveDbContext db, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        return user;
    }

    internal static InfrastructureDeviceEventSink CreateSink(
        ServiceProvider provider,
        Guid instanceId,
        TestClock clock,
        IDeviceRealtimeNotifier notifier,
        InfrastructureDeviceStateFeed? deviceStateFeed = null,
        InfrastructureTypedDeviceStateFeed? typedFeed = null)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            deviceStateFeed ?? new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            typedFeed ?? new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private static DeviceService CreateDeviceService(ReeveDbContext db, TestClock clock)
    {
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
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
            instanceRows: new TablePluginInstanceRowStore(Substitute.For<IServiceScopeFactory>()),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            poolHostRule: FixedPoolHostRule.Never(), assemblyPaths: new InstalledAssemblyPaths(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()), Substitute.For<IServiceScopeFactory>(), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance), remotePlugins: Reeve.Tests.Shared.NoRemotePlugins.Lookup);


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
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: FixedPoolHostRefusals.Never());
    }

    internal static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock, IDeviceRealtimeNotifier notifier)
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
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }
}
