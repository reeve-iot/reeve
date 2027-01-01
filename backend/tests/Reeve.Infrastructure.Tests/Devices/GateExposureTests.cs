using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class GateExposureTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-21T12:00:00Z");

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task With_every_source_offline_the_source_the_bridge_shows_is_the_one_captured_last()
    {
        var pluginId = Guid.NewGuid();
        var seenLater = new DeviceSource(pluginId, "seen-later", "Switch", null, Now);
        var capturedLater = new DeviceSource(pluginId, "captured-later", "Switch", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Switch", "Hall", null, seenLater, Now);
        device.AttachSource(capturedLater, Now.AddTicks(1));
        device.RecordSourceHealth(seenLater.Id, SourceHealth.Offline, Now.AddSeconds(1));
        device.RecordSourceHealth(capturedLater.Id, SourceHealth.Offline, Now.AddSeconds(1));
        db.LogicalDevices.Add(device);
        AddState(seenLater.Id, capturedAt: Now.AddHours(-2), lastSeenAt: Now);
        AddState(capturedLater.Id, capturedAt: Now.AddHours(-1), lastSeenAt: Now.AddHours(-3));
        await db.SaveChangesAsync();

        var shown = await GateExposure.IsActiveSourceAsync(db, device.Id, capturedLater.Id, 2, CancellationToken.None);
        var other = await GateExposure.IsActiveSourceAsync(db, device.Id, seenLater.Id, 2, CancellationToken.None);

        shown.Should().BeTrue();
        other.Should().BeFalse();
    }

    private void AddState(Guid sourceId, DateTimeOffset capturedAt, DateTimeOffset lastSeenAt) =>
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, capturedAt, lastSeenAt,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(DeviceType.Switch, []), CapabilityDescriptorSerialization.Options)));
}
