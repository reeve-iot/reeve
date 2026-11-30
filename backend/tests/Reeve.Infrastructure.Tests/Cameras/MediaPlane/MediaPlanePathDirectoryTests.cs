using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlanePathDirectoryTests
{
    private static readonly Guid Instance = Guid.Parse("44444444-4444-4444-4444-444444444444");

    [Fact]
    public void A_known_camera_is_found_by_the_name_the_plane_knows_it_by()
    {
        var directory = MediaPlanePathDirectory.Of(
        [
            new MediaPlaneCameraIdentity(Guid.Parse("11111111-1111-4111-8111-111111111111"), Instance, "cam-1", "Front door"),
        ]);

        var found = directory.Find(MediaPlanePathNames.For(Instance, "cam-1"));

        found!.DeviceName.Should().Be("Front door");
    }

    [Fact]
    public void Two_plugins_publishing_the_same_source_id_are_not_confused()
    {
        var other = Guid.Parse("55555555-5555-4555-8555-555555555555");
        var directory = MediaPlanePathDirectory.Of(
        [
            new MediaPlaneCameraIdentity(Guid.NewGuid(), Instance, "cam-1", "Front door"),
            new MediaPlaneCameraIdentity(Guid.NewGuid(), other, "cam-1", "Garage"),
        ]);

        directory.Find(MediaPlanePathNames.For(Instance, "cam-1"))!.DeviceName.Should().Be("Front door");
        directory.Find(MediaPlanePathNames.For(other, "cam-1"))!.DeviceName.Should().Be("Garage");
    }

    [Fact]
    public void A_duplicate_camera_leaves_the_last_one_registered()
    {
        var directory = MediaPlanePathDirectory.Of(
        [
            new MediaPlaneCameraIdentity(Guid.NewGuid(), Instance, "cam-1", "Front door"),
            new MediaPlaneCameraIdentity(Guid.NewGuid(), Instance, "cam-1", "Front door (replaced)"),
        ]);

        directory.Find(MediaPlanePathNames.For(Instance, "cam-1"))!.DeviceName.Should().Be("Front door (replaced)");
    }

    [Fact]
    public void A_path_no_camera_claims_is_an_orphan()
    {
        var directory = MediaPlanePathDirectory.Of([]);

        directory.Find("reeve-deadbeef").Should().BeNull();
    }

    [Fact]
    public void A_directory_built_from_many_cameras_finds_every_one_of_them()
    {
        var cameras = Enumerable.Range(0, 50)
            .Select(i => new MediaPlaneCameraIdentity(Guid.NewGuid(), Instance, $"cam-{i}", $"Camera {i}"))
            .ToList();
        var directory = MediaPlanePathDirectory.Of(cameras);

        foreach (var camera in cameras)
        {
            directory.Find(MediaPlanePathNames.For(camera.PluginInstanceId, camera.DeviceSourceId))!
                .DeviceId.Should().Be(camera.DeviceId);
        }

        directory.Find(MediaPlanePathNames.For(Instance, "cam-not-in-the-list")).Should().BeNull();
    }
}
