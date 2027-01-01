using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceCapabilityRowsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static readonly DeviceIngestViewCache Views = IngestViewCaching.Standalone(new TestClock(Now));

    [Fact]
    public async Task An_upsert_that_rewrites_what_the_row_holds_counts_as_nothing_written()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"capability-rows-{Guid.NewGuid():N}");
        var source = new DeviceSource(Guid.NewGuid(), "probe-1", "Sensor", "1.0", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Probe", null, source, Now);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        List<DeviceCapabilityDefinition> declared =
        [
            new("mode", "Mode", true, null, ["eco", "fast"]),
            new("temperature", "Temperature", false, "°C", null),
        ];

        var first = await DeviceCapabilityRows.UpsertAsync(db, device.Id, declared, CancellationToken.None);
        var same = await DeviceCapabilityRows.UpsertAsync(db, device.Id, declared, CancellationToken.None);
        var oneChanged = await DeviceCapabilityRows.UpsertAsync(
            db, device.Id, [declared[0] with { AllowedValues = ["eco"] }, declared[1]], CancellationToken.None);

        first.Should().Be(2);
        same.Should().Be(0);
        oneChanged.Should().Be(1);
    }

    [Fact]
    public async Task A_source_s_sync_keeps_the_rows_and_names_another_source_of_the_device_declares()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"capability-rows-{Guid.NewGuid():N}");
        var proxy = new DeviceSource(Guid.NewGuid(), "esphome-1", "Sensor", "1.0", Now);
        var native = new DeviceSource(Guid.NewGuid(), "ble-1", "Sensor", "1.0", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Living room", null, proxy, Now);
        device.AttachSource(native, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(native.Id, null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(DeviceType.Sensor,
                    [new CapabilityAvailability("humidity", CapabilityKind.Number, Controllable: false, "Humidity")]),
                CapabilityDescriptorSerialization.Options)));
        var humidity = new DeviceCapability(Guid.NewGuid(), device.Id, "humidity", "Humidity", false, "%");
        humidity.SetFriendlyName("Bathroom humidity");
        db.DeviceCapabilities.AddRange(
            humidity,
            new DeviceCapability(Guid.NewGuid(), device.Id, "temperature", "Temperature", false, "°C"),
            new DeviceCapability(Guid.NewGuid(), device.Id, "battery", "Battery", false, "%"));
        await db.SaveChangesAsync();

        await DeviceCapabilityRows.SyncAsync(db, Views, device.Id, proxy.Id,
            [new DeviceCapabilityDefinition("temperature", "Temperature", false, "°C", null)], CancellationToken.None);

        var rows = await db.DeviceCapabilities.AsNoTracking().Where(c => c.LogicalDeviceId == device.Id)
            .ToDictionaryAsync(c => c.CapabilityKey, c => c.FriendlyName);
        rows.Should().BeEquivalentTo(new Dictionary<string, string?> { ["humidity"] = "Bathroom humidity", ["temperature"] = null });
    }

    [Fact]
    public async Task A_read_only_higher_priority_source_syncing_last_leaves_the_key_controllable_with_its_own_unit()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"capability-rows-{Guid.NewGuid():N}");
        var preferred = new DeviceSource(Guid.NewGuid(), "ble-1", "Thermostat", "1.0", Now);
        var fallback = new DeviceSource(Guid.NewGuid(), "esphome-1", "Thermostat", "1.0", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Thermostat", "Hall", null, preferred, Now);
        device.AttachSource(fallback, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(fallback.Id, null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(DeviceType.Sensor,
                    [new CapabilityAvailability("setpoint", CapabilityKind.Number, Controllable: true, "Setpoint")]),
                CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();

        await DeviceCapabilityRows.SyncAsync(db, Views, device.Id, fallback.Id,
            [new DeviceCapabilityDefinition("setpoint", "Setpoint", true, "F", null)], CancellationToken.None);
        await DeviceCapabilityRows.SyncAsync(db, Views, device.Id, preferred.Id,
            [new DeviceCapabilityDefinition("setpoint", "Target", false, "C", null)], CancellationToken.None);

        var row = await db.DeviceCapabilities.AsNoTracking().SingleAsync(c => c.LogicalDeviceId == device.Id);
        row.IsControllable.Should().BeTrue();
        row.Unit.Should().Be("C");
        row.DisplayName.Should().Be("Target");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task Declaring_the_same_capabilities_again_writes_nothing_and_a_change_is_one_write(int count)
    {
        var counter = new CommandCounter();
        await using var db = TestDbContextFactory.Create($"capability-rows-{Guid.NewGuid():N}", interceptors: [counter]);
        var source = new DeviceSource(Guid.NewGuid(), "probe-1", "Sensor", "1.0", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Probe", null, source, Now);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        var declared = Enumerable.Range(0, count)
            .Select(n => new DeviceCapabilityDefinition($"key{n}", $"Key {n}", n % 2 == 0, "°C", ["eco", "głośno"]))
            .ToList();

        var first = await WritesOfAsync(declared);
        var unchanged = await WritesOfAsync(declared);
        var renamed = declared.Select((definition, n) => n == 0 ? definition with { DisplayName = "Renamed" } : definition).ToList();
        var oneChanged = await WritesOfAsync(renamed);

        first.Should().Be(1);
        unchanged.Should().Be(0);
        oneChanged.Should().Be(1);
        var stored = await db.DeviceCapabilities.AsNoTracking().Where(c => c.LogicalDeviceId == device.Id).ToListAsync();
        stored.Should().HaveCount(count);
        stored.Single(c => c.CapabilityKey == "key0").DisplayName.Should().Be("Renamed");
        stored.Should().OnlyContain(c => c.Unit == "°C"
            && JsonSerializer.Deserialize<string[]>(c.AllowedValuesJson!)!.SequenceEqual(new[] { "eco", "głośno" }));

        async Task<int> WritesOfAsync(IReadOnlyCollection<DeviceCapabilityDefinition> capabilities)
        {
            var before = counter.Total;
            await DeviceCapabilityRows.SyncAsync(db, Views, device.Id, source.Id, capabilities, CancellationToken.None);
            return counter.Commands.Skip(before).Count(command => !command.TrimStart().StartsWith("SELECT", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("Program", true, "min", "eco,fast")]
    [InlineData("Mode", false, "min", "eco,fast")]
    [InlineData("Mode", true, "s", "eco,fast")]
    [InlineData("Mode", true, null, "eco,fast")]
    [InlineData("Mode", true, "min", "eco")]
    [InlineData("Mode", true, "min", null)]
    public async Task A_change_of_any_declared_field_is_stored_and_the_name_a_user_gave_stays(
        string displayName, bool controllable, string? unit, string? allowedValues)
    {
        var changed = new DeviceCapabilityDefinition("mode", displayName, controllable, unit, allowedValues?.Split(','));
        await using var db = await TestDbContextFactory.CreateAsync($"capability-rows-{Guid.NewGuid():N}");
        var source = new DeviceSource(Guid.NewGuid(), "washer-1", "Washer", "1.0", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Washer", "Washer", null, source, Now);
        db.LogicalDevices.Add(device);
        var mode = new DeviceCapability(Guid.NewGuid(), device.Id, "mode", "Mode", true, "min", """["eco","fast"]""");
        mode.SetFriendlyName("Programme");
        db.DeviceCapabilities.Add(mode);
        await db.SaveChangesAsync();

        await DeviceCapabilityRows.SyncAsync(db, Views, device.Id, source.Id, [changed], CancellationToken.None);

        var row = await db.DeviceCapabilities.AsNoTracking().SingleAsync(c => c.LogicalDeviceId == device.Id);
        row.Id.Should().Be(mode.Id);
        row.FriendlyName.Should().Be("Programme");
        var allowed = row.AllowedValuesJson is null ? null : JsonSerializer.Deserialize<string[]>(row.AllowedValuesJson);
        new DeviceCapabilityDefinition(row.CapabilityKey, row.DisplayName, row.IsControllable, row.Unit, allowed)
            .Should().BeEquivalentTo(changed);
    }
}
