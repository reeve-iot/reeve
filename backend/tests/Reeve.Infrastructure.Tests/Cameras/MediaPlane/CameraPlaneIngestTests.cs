using Reeve.Infrastructure.Cameras.MediaPlane;
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class CameraPlaneIngestTests
{
    private static readonly Uri Camera = new("rtsp://192.0.2.11:554/stream1");

    [Fact]
    public void An_address_the_plane_can_dial_says_so()
    {
        var ingest = CameraPlaneIngest.Pull(Camera, "viewer", "not-a-real-password");

        ingest.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        ingest.Address.Should().Be(Camera);
    }

    [Fact]
    public void A_camera_the_plane_cannot_dial_declares_no_address()
    {
        var ingest = CameraPlaneIngest.HostNegotiated;

        ingest.Kind.Should().Be(CameraPlaneIngestKind.HostNegotiated);
        ingest.Address.Should().BeNull();
    }

    [Fact]
    public void The_two_shapes_are_not_each_other()
    {
        CameraPlaneIngest.Pull(Camera).Should().NotBe(CameraPlaneIngest.HostNegotiated);
    }

    [Fact]
    public void One_declaration_made_twice_is_one_value()
    {
        CameraPlaneIngest.Pull(Camera, "viewer", "not-a-real-password")
            .Should().Be(CameraPlaneIngest.Pull(Camera, "viewer", "not-a-real-password"));
    }

    [Fact]
    public void Printing_a_declaration_does_not_print_the_cameras_password()
    {
        CameraPlaneIngest.Pull(Camera, "viewer", "not-a-real-password").ToString()
            .Should().NotContain("not-a-real-password");
    }

    [Fact]
    public void An_address_is_required_of_the_shape_that_is_an_address()
    {
        var declaring = () => CameraPlaneIngest.Pull(null!);

        declaring.Should().Throw<ArgumentNullException>();
    }
}

public class CameraMediaPlaneLadderTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(14)]
    [InlineData(16)]
    public void The_two_deadlines_this_backend_owns_nest_around_the_planes_own_inside_the_viewers_window(int read)
    {
        var options = new MediaPlaneSettings { PlaneReadTimeout = TimeSpan.FromSeconds(read) };

        options.IngestBudget.Should().BeLessThan(options.PlaneReadTimeout);
        options.PlaneReadTimeout.Should().BeLessThan(options.WhepWait);
        options.WhepWait.Should().BeLessThan(TimeSpan.FromSeconds(20), "the browser gives the whole negotiation twenty seconds");
    }

    [Fact]
    public void A_budget_that_was_named_outright_is_not_derived_over()
    {
        var options = new MediaPlaneSettings
        {
            PlaneReadTimeout = TimeSpan.FromSeconds(30),
            IngestBudget = TimeSpan.FromSeconds(3),
        };

        options.IngestBudget.Should().Be(TimeSpan.FromSeconds(3));
        options.WhepWait.Should().Be(TimeSpan.FromSeconds(32));
    }
}
