using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceCapabilityRowsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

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

        await DeviceCapabilityRows.SyncAsync(db, device.Id, proxy.Id,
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

        await DeviceCapabilityRows.SyncAsync(db, device.Id, fallback.Id,
            [new DeviceCapabilityDefinition("setpoint", "Setpoint", true, "F", null)], CancellationToken.None);
        await DeviceCapabilityRows.SyncAsync(db, device.Id, preferred.Id,
            [new DeviceCapabilityDefinition("setpoint", "Target", false, "C", null)], CancellationToken.None);

        var row = await db.DeviceCapabilities.AsNoTracking().SingleAsync(c => c.LogicalDeviceId == device.Id);
        row.IsControllable.Should().BeTrue();
        row.Unit.Should().Be("C");
        row.DisplayName.Should().Be("Target");
    }
}
