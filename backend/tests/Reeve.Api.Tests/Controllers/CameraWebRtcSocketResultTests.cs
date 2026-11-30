using Reeve.Application.Cameras.MediaPlane;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Api.Tests.Controllers;

public class CameraWebRtcSocketResultTests
{
    private static readonly Guid Instance = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private sealed class FakeSession : ICameraWebRtcSession
    {
        public bool Disposed { get; private set; }

        public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(bool Released, FakeSession Session, DefaultHttpContext Http)> RunAsync(
        CameraWebRtcOpening opening)
    {
        var session = opening.Session as FakeSession ?? new FakeSession();
        var opener = Substitute.For<ICameraWebRtcSessionOpener>();
        opener.OpenAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(opening));

        var released = false;
        var result = new CameraWebRtcSocketResult(
            new CameraMediaRoute(Instance, "cam-1", DeviceType.Camera),
            new CameraWebRtcSessionOptions(),
            opener,
            new CameraViewerSlot(
                () => Task.FromResult(CameraSlotRenewalResult.Renewed),
                () => { released = true; return Task.CompletedTask; },
                TimeSpan.FromMinutes(5), TimeProvider.System),
            NullLogger.Instance,
            Substitute.For<IViewerIceServers>(),
            Guid.NewGuid(),
            Guid.NewGuid());

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        return (released, session, http);
    }

    [Fact]
    public async Task Gives_everything_back_when_the_socket_cannot_be_upgraded()
    {
        var session = new FakeSession();

        var (released, _, _) = await RunAsync(CameraWebRtcOpening.Open(session));

        released.Should().BeTrue();
        session.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Answers_a_status_and_keeps_no_slot_when_the_camera_opens_nothing()
    {
        var (released, _, _) = await RunAsync(CameraWebRtcOpening.NotSupported);

        released.Should().BeTrue();
    }

    [Fact]
    public async Task Tells_the_viewer_the_reason_the_camera_gave()
    {
        var (_, _, http) = await RunAsync(CameraWebRtcOpening.Refused(
            CameraEndReason.Busy, "The camera is already streaming to someone else"));

        http.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body).ReadToEndAsync();
        body.Should().Contain("already streaming to someone else");
    }

    [Fact]
    public async Task Answers_not_found_for_a_device_that_has_no_negotiation_at_all()
    {
        var (_, _, http) = await RunAsync(CameraWebRtcOpening.NotSupported);

        http.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }
}
