using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveDetailReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task The_typed_device_detail_answers_the_state_only_the_grain_holds()
    {
        var (device, userId) = await ReportedAsync(TestLamps.Light(brightness: 70));
        await using var database = world.Database();

        var detail = await Devices(database, device).GetTypedDeviceAsync(userId, device.DeviceId);

        detail.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    [Fact]
    public async Task The_physical_device_detail_answers_the_state_only_the_grain_holds()
    {
        var (device, userId) = await ReportedAsync(TestLamps.Light(brightness: 70));
        await using var database = world.Database();
        var authorization = world.Authorization(database);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var service = new PhysicalDeviceService(
            database, world.Clock, accessor, authorization,
            TestAccessContexts.Create(database, authorization, accessor),
            LiveDeviceWorld.Plugin(device).Manager, TestSessionLoss.None(), world.States, PluginViews.Over(database));

        var detail = await service.GetPhysicalDeviceAsync(userId, device.SourceId);

        detail.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    [Fact]
    public async Task A_raw_write_accepts_an_unmapped_property_only_the_grain_knows()
    {
        var (device, userId) = await ReportedAsync(TestLamps.Light(vendorMode: "eco"));
        await using var database = world.Database();
        using var value = JsonDocument.Parse("\"boost\"");

        var response = await Devices(database, device).SetRawPropertiesAsync(
            userId, device.DeviceId, new Dictionary<string, JsonElement> { ["vendor_mode"] = value.RootElement });

        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
    }

    private DeviceService Devices(ReeveDbContext database, SeededDevice device) =>
        world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States);

    private async Task<(SeededDevice Device, Guid UserId)> ReportedAsync(
        Contracts.Devices.Canonical.LightDevice held)
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await world.ReportAsync(device, held);
        return (device, await world.SeedMemberAsync());
    }
}
