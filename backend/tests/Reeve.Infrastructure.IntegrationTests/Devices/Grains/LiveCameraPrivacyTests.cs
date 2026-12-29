using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Cameras;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cameras;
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
        await using var database = world.Database();
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var access = new CameraMediaAccess(
            database,
            TestAccessContexts.CreateOverStateLoadedNow(database, world.Authorization(database), accessor),
            world.Clock,
            world.States);

        var route = await access.ResolveAsync(userId, device.DeviceId, CancellationToken.None);

        route!.StillWithheldBy.Should().Be(expected);
    }

    private static CanonicalContracts.CameraDevice Camera(bool shutter, bool livestream) =>
        new(Guid.NewGuid(), "ext-camera", "Door", Online: true, LastUpdateUtc: DeviceRows.Start,
            PrivacyShutter: shutter, LivestreamPrivacy: livestream);
}
