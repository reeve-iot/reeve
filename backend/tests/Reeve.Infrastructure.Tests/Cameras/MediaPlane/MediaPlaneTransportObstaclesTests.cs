using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneTransportObstaclesTests
{
    private static readonly Guid Instance = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private const string Camera = "cam-1";

    public interface IPlanePlugin : IReevePlugin, ICameraPlaneIngestSource;

    private static Task<CameraTransportObstacle> AskAsync(
        IReevePlugin? plugin,
        bool planeConfigured,
        bool remuxConfigured = false,
        StoredMediaPlaneSwitches? asked = null)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);

        var deployment = new CameraMediaPlaneOptions
        {
            Enabled = planeConfigured,
            ControlAddress = planeConfigured ? new Uri("http://plane.invalid:9997/") : null,
            SignallingAddress = planeConfigured ? new Uri("http://plane.invalid:8889/") : null,
            Username = planeConfigured ? "reeve" : null,
            RemuxAddress = remuxConfigured ? new Uri("http://remux.invalid:1984/") : null,
            RtspAddress = remuxConfigured ? new Uri("rtsp://plane.invalid:8554/") : null,
        };

        return new MediaPlaneTransportObstacles(
            manager,
            Options.Create(deployment),
            MediaPlaneSwitchesTests.Over(deployment, asked ?? new StoredMediaPlaneSwitches(true, true, true)),
            NullLogger<MediaPlaneTransportObstacles>.Instance)
            .ForAsync(Instance, Camera, CancellationToken.None);
    }

    private static IPlanePlugin ACameraThatNeedsThePlane()
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.HostNegotiated));
        return plugin;
    }

    [Fact]
    public async Task Names_the_plane_for_a_camera_that_would_have_used_one()
    {
        var obstacle = await AskAsync(ACameraThatNeedsThePlane(), planeConfigured: false);

        obstacle.Should().Be(CameraTransportObstacle.MediaPlaneNotConfigured);
    }

    [Fact]
    public async Task Names_nothing_when_the_plane_is_configured_and_still_offered_no_transport()
    {
        var obstacle = await AskAsync(ACameraThatNeedsThePlane(), planeConfigured: true);

        obstacle.Should().Be(CameraTransportObstacle.Unknown);
    }

    [Fact]
    public async Task Never_asks_a_plugin_that_could_not_use_a_plane_at_all()
    {
        var obstacle = await AskAsync(Substitute.For<IReevePlugin>(), planeConfigured: false);

        obstacle.Should().Be(CameraTransportObstacle.Unknown);
    }

    [Fact]
    public async Task Names_nothing_for_a_camera_its_own_plugin_would_not_put_on_a_plane()
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(null));

        var obstacle = await AskAsync(plugin, planeConfigured: false);

        obstacle.Should().Be(CameraTransportObstacle.Unknown);
    }

    [Fact]
    public async Task A_plugin_that_faults_has_not_said_the_plane_is_missing()
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns<ValueTask<CameraPlaneIngest?>>(_ => throw new InvalidOperationException("wedged"));

        var obstacle = await AskAsync(plugin, planeConfigured: false);

        obstacle.Should().Be(CameraTransportObstacle.Unknown);
    }

    [Fact]
    public async Task A_plane_backed_camera_whose_transports_are_switched_off_says_so()
    {
        var obstacle = await AskAsync(
            ACameraThatNeedsThePlane(),
            planeConfigured: true,
            remuxConfigured: true,
            asked: new StoredMediaPlaneSwitches(false, false, false));

        obstacle.Should().Be(CameraTransportObstacle.MediaPlaneTransportDisabled);
    }

    [Fact]
    public async Task A_deployed_plane_with_its_transports_on_still_says_nothing()
    {
        var obstacle = await AskAsync(
            ACameraThatNeedsThePlane(), planeConfigured: true, remuxConfigured: true);

        obstacle.Should().Be(CameraTransportObstacle.Unknown);
    }

    [Fact]
    public async Task A_rung_stored_on_for_a_half_nothing_rendered_is_still_nothing_to_watch_on()
    {
        var obstacle = await AskAsync(
            ACameraThatNeedsThePlane(),
            planeConfigured: true,
            remuxConfigured: false,
            asked: new StoredMediaPlaneSwitches(false, true, true));

        obstacle.Should().Be(CameraTransportObstacle.MediaPlaneTransportDisabled);
    }
}
