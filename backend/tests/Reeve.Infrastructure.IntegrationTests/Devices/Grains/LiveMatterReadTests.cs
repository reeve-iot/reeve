using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveMatterReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task The_probe_answers_the_version_only_the_grain_holds_and_the_availability()
    {
        var (device, version) = await ReportedAsync();
        await using var services = world.Services(world.States);

        var probe = (await Reader(services).ProbeAsync([device.DeviceId], CancellationToken.None))[device.DeviceId];

        probe.Should().Be(new MatterBridgeLiveStateProbe(device.SourceId, version, true));
        (await world.RowAsync(device.SourceId))!.Version.Should().NotBe(version);
    }

    [Fact]
    public async Task The_live_state_answers_the_values_only_the_grain_holds()
    {
        var (device, version) = await ReportedAsync();
        await using var services = world.Services(world.States);

        var state = (await Reader(services).ReadAsync([device.DeviceId], CancellationToken.None))[device.DeviceId];

        state.SourceId.Should().Be(device.SourceId);
        state.StateVersion.Should().Be(version);
        state.Online.Should().BeTrue();
        state.CanonicalState["light.brightness"]!.Number.Should().Be(70);
    }

    [Fact]
    public async Task The_snapshot_content_answers_the_values_only_the_grain_holds()
    {
        var (device, _) = await ReportedAsync();
        await using var services = world.Services(world.States);

        var content = (await Reader(services).ReadSnapshotContentAsync([device.DeviceId], CancellationToken.None))[device.DeviceId];

        content.Availability.Should().Be("Online");
        content.Descriptor.Should().NotBeNull();
        content.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    private EfMatterBridgeLiveStateReader Reader(IServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), world.States);

    private async Task<(SeededDevice Device, long Version)> ReportedAsync()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        return (device, await world.ReportAsync(device, TestLamps.Light(brightness: 70)));
    }
}
