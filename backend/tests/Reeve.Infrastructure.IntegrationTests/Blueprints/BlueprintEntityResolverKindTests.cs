using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintEntityResolverKindTests
{
    [Fact]
    public async Task GetDeviceCapabilitiesAsync_ReturnsKindsFromTheSourceDescriptor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetDeviceCapabilitiesAsync_ReturnsKindsFromTheSourceDescriptor));
        var now = new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero);

        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId,
            externalId: "outlet-kind-1",
            friendlyName: "Balcony Outlet",
            deviceType: "Outlet",
            roomId: null,
            availability: DeviceAvailability.Online,
            now: now);
        await dbContext.SaveChangesAsync();

        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), deviceId, "outlet.channels", "Channels", true, null),
            new DeviceCapability(Guid.NewGuid(), deviceId, "outlet.voltage", "Voltage", false, "V"));

        var descriptor = new CapabilityAvailabilityDescriptor(
            CanonicalDeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels"),
                new CapabilityAvailability("outlet.voltage", CapabilityKind.Number, false, "Voltage", Unit: "volt"),
            });
        var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);

        var sourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            sourceId,
            rawPayloadJson: JsonDocument.Parse("{}"),
            capturedAtUtc: now,
            lastSeenAtUtc: now,
            typedStateJson: null,
            capabilityDescriptorJson: descriptorDoc));
        await dbContext.SaveChangesAsync();

        var resolver = new BlueprintEntityResolver(dbContext);

        var result = await resolver.GetDeviceCapabilitiesAsync(Guid.NewGuid(), new HashSet<Guid> { deviceId });

        result.Should().ContainKey(deviceId);
        var caps = result[deviceId];
        caps.Should().ContainKey("outlet.voltage").WhoseValue.Should().Be(CapabilityKind.Number);
        caps.Should().ContainKey("outlet.channels").WhoseValue.Should().Be(CapabilityKind.Channel);
    }
}
