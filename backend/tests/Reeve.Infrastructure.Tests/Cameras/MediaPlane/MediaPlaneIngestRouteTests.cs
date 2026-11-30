using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneIngestRouteTests
{
    private static readonly Guid Instance = Guid.Parse("77777777-7777-7777-7777-777777777777");

    [Theory]
    [InlineData("kamera/podwórko")]
    [InlineData("../../etc/passwd")]
    [InlineData("🎥")]
    public void A_device_id_of_any_shape_survives_the_round_trip(string deviceSourceId)
    {
        var reference = MediaPlaneIngestRoute.Reference(deviceSourceId);

        MediaPlaneIngestRoute.TryReadReference(reference, out var read).Should().BeTrue();
        read.Should().Be(deviceSourceId);
    }

    [Theory]
    [InlineData("front-door")]
    [InlineData("kamera/podwórko")]
    [InlineData("?query=1&other=2")]
    public void The_reference_is_one_url_segment_and_needs_no_escaping(string deviceSourceId)
    {
        var reference = MediaPlaneIngestRoute.Reference(deviceSourceId);

        reference.Should().NotContain("/").And.NotContain("?").And.NotContain("%");
        Uri.EscapeDataString(reference).Should().Be(reference);
    }

    [Theory]
    [InlineData("not base64url at all!")]
    [InlineData("")]
    public void A_reference_nothing_here_wrote_is_refused_rather_than_guessed(string reference)
    {
        MediaPlaneIngestRoute.TryReadReference(reference, out _).Should().BeFalse();
    }

    [Fact]
    public void The_path_names_the_plugin_and_the_camera_it_will_be_asked_for()
    {
        var path = MediaPlaneIngestRoute.For(Instance, "front-door");

        path.Should().StartWith("api/camera-plane/ingest/");
        path.Should().Contain(Instance.ToString("N"));
        path.Should().EndWith(MediaPlaneIngestRoute.Reference("front-door"));
    }

    [Fact]
    public void The_teardown_sits_under_the_camera_it_ends()
    {
        var handle = Guid.NewGuid();

        MediaPlaneIngestRoute.SessionFor(Instance, "front-door", handle)
            .Should().StartWith(MediaPlaneIngestRoute.For(Instance, "front-door") + "/session/")
            .And.EndWith(handle.ToString("N"));
    }
}
