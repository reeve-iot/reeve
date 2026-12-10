using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public partial class MediaPlanePathNamesTests
{
    private static readonly Guid Instance = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Another = Guid.Parse("55555555-5555-5555-5555-555555555555");

    [Fact]
    public void Two_cameras_of_one_plugin_are_two_paths()
    {
        MediaPlanePathNames.For(Instance, "front-door")
            .Should().NotBe(MediaPlanePathNames.For(Instance, "back-garden"));
    }

    [Fact]
    public void One_device_id_shared_by_two_plugins_is_still_two_paths()
    {
        MediaPlanePathNames.For(Instance, "camera-1")
            .Should().NotBe(MediaPlanePathNames.For(Another, "camera-1"));
    }

    [Fact]
    public void The_same_camera_is_the_same_path_every_time()
    {
        MediaPlanePathNames.For(Instance, "front-door")
            .Should().Be(MediaPlanePathNames.For(Instance, "front-door"));
    }

    [Theory]
    [InlineData("front-door")]
    [InlineData("kamera/podwórko")]
    [InlineData("../../etc/passwd")]
    [InlineData("one two three")]
    [InlineData("?query=1&other=2")]
    [InlineData("🎥")]
    public void A_device_id_of_any_shape_becomes_one_legal_path_segment(string deviceSourceId)
    {
        var path = MediaPlanePathNames.For(Instance, deviceSourceId);

        UrlSafeToken().IsMatch(path).Should().BeTrue(
            "the plane's path names and a URL segment both allow only these, and {0} produced {1}",
            deviceSourceId, path);
        Uri.EscapeDataString(path).Should().Be(path, "an escaped name would address a different path");
    }

    [Fact]
    public void A_camera_with_no_device_id_is_not_a_path_at_all()
    {
        var naming = () => MediaPlanePathNames.For(Instance, "  ");

        naming.Should().Throw<ArgumentException>();
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex UrlSafeToken();
}
