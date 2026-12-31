using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Cameras;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveCameraPrivacyTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Theory]
    [InlineData(true, false, CameraStillWithholding.PrivacyShutterClosed)]
    [InlineData(false, true, CameraStillWithholding.LivestreamPrivacyOn)]
    public async Task Privacy_switched_on_in_the_grain_only_withholds_the_media(
        bool shutter, bool livestream, CameraStillWithholding expected)
    {
        var device = await world.SeedAsync(Camera(false, false));
        await world.ReportAsync(device, Camera(shutter, livestream));
        var userId = await world.SeedMemberAsync();
        await using var services = world.Services(world.States);
        using var views = world.IngestViews(services);
        await using var database = world.Database();

        var route = await Access(database, views).ResolveAsync(userId, device.DeviceId, CancellationToken.None);

        route!.StillWithheldBy.Should().Be(expected);
    }

    [Fact]
    public async Task Privacy_the_grain_holds_withholds_the_picture_with_a_held_view()
    {
        var device = await world.SeedAsync(Camera(false, false));
        var userId = await world.SeedMemberAsync();
        await using var services = world.Services(world.States);
        using var views = world.IngestViews(services);
        await using var database = world.Database();
        var access = Access(database, views);
        (await access.ResolveAsync(userId, device.DeviceId, CancellationToken.None))!.StillWithheldBy.Should().BeNull();
        await world.ReportAsync(device, Camera(true, false));

        var route = await access.ResolveAsync(userId, device.DeviceId, CancellationToken.None);

        route!.StillWithheldBy.Should().Be(CameraStillWithholding.PrivacyShutterClosed);
    }

    private CameraMediaAccess Access(ReeveDbContext database, DeviceIngestViewCache views)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        return new CameraMediaAccess(
            views,
            TestAccessContexts.CreateOverStateLoadedNow(database, world.Authorization(database), accessor),
            world.Clock,
            world.States);
    }

    private static CanonicalContracts.CameraDevice Camera(bool shutter, bool livestream) =>
        new(Guid.NewGuid(), "ext-camera", "Door", Online: true, LastUpdateUtc: DeviceRows.Start,
            PrivacyShutter: shutter, LivestreamPrivacy: livestream);
}
