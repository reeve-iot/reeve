using Reeve.Application.Cameras.MediaPlane;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Contracts.Cameras;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Api.Tests.Controllers;

public class CameraStreamInfoTests
{
    private static readonly Guid Viewer = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Device = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Instance = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static CameraMediaOrigin AnOrigin() => new(
        new Uri("http://camera-workload:1985"), "/media/snapshot", "/media/stream.mp4");

    private static CameraMediaController AController(
        CameraMediaOrigin? origin,
        bool negotiates,
        CameraTransportObstacle obstacle = CameraTransportObstacle.Unknown)
    {
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(Viewer, Device, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Instance, "cam-1", DeviceType.Camera));

        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Instance, "cam-1", Arg.Any<CancellationToken>()).Returns(origin);

        var obstacles = Substitute.For<ICameraTransportObstacles>();
        obstacles.ForAsync(Instance, "cam-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(obstacle));

        var opener = Substitute.For<ICameraWebRtcSessionOpener>();
        opener.CanNegotiateAsync(Instance, "cam-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(negotiates));

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Viewer.ToString())], "test")),
        };

        return new CameraMediaController(
            access,
            origins,
            TestStillOrigins.WithoutAPlane(),
            Substitute.For<ICameraViewerSlotGate>(),
            new CameraProxyClient(new HttpClient(), NullLogger<CameraProxyClient>.Instance),
            opener,
            NullLoggerFactory.Instance,
            Options.Create(new CameraMediaOptions()),
            obstacles,
            TimeProvider.System,
            Substitute.For<IViewerIceServers>(),
            new Reeve.Api.Hubs.CredentialConnectionRegistry())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static async Task<CameraStreamInfoResponse> InfoAsync(
        CameraMediaOrigin? origin, bool negotiates)
    {
        var result = await AController(origin, negotiates)
            .GetStreamInfo(Device, CancellationToken.None);

        return result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CameraStreamInfoResponse>().Subject;
    }

    [Fact]
    public async Task Advertises_the_transports_a_proxied_camera_has()
    {
        var info = await InfoAsync(AnOrigin(), negotiates: false);

        info.Snapshot.Should().Be($"/api/devices/{Device}/camera/snapshot");
        info.Mse.Should().Be($"/api/devices/{Device}/camera/stream.mp4");
        info.WebRtc.Should().BeNull();
    }

    [Fact]
    public async Task Advertises_a_negotiating_camera_that_publishes_no_media_at_all()
    {
        var info = await InfoAsync(origin: null, negotiates: true);

        info.WebRtc.Should().Be($"/api/devices/{Device}/camera/webrtc.ws");
        info.Snapshot.Should().BeNull();
        info.Mse.Should().BeNull();
    }

    [Fact]
    public async Task Advertises_both_when_a_camera_offers_both()
    {
        var info = await InfoAsync(AnOrigin(), negotiates: true);

        info.Mse.Should().Be($"/api/devices/{Device}/camera/stream.mp4");
        info.WebRtc.Should().Be($"/api/devices/{Device}/camera/webrtc.ws");
    }

    [Fact]
    public async Task Reports_a_camera_with_no_transport_at_all_as_unavailable()
    {
        var result = await AController(origin: null, negotiates: false)
            .GetStreamInfo(Device, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task Says_the_plane_is_not_configured_rather_than_blaming_the_camera()
    {
        var result = await AController(
                origin: null, negotiates: false, obstacle: CameraTransportObstacle.MediaPlaneNotConfigured)
            .GetStreamInfo(Device, CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problem.Extensions["errorCode"].Should().Be("MediaPlaneNotConfigured");
    }

    [Fact]
    public async Task Says_the_transports_were_switched_off_rather_than_blaming_the_camera()
    {
        var result = await AController(
                origin: null, negotiates: false, obstacle: CameraTransportObstacle.MediaPlaneTransportDisabled)
            .GetStreamInfo(Device, CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problem.Extensions["errorCode"].Should().Be("MediaPlaneTransportDisabled");
    }

    [Fact]
    public async Task Blames_nothing_in_particular_when_there_is_nothing_to_blame()
    {
        var result = await AController(origin: null, negotiates: false)
            .GetStreamInfo(Device, CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problem.Extensions.Should().NotContainKey("errorCode");
    }
}
