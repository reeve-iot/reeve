using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class CameraPlaneIngestControllerTests
{
    private static readonly Guid Instance = Guid.Parse("17aa03e6-018b-4af2-ac73-72cacd1c894d");
    private const string SourceId = "3185573478079633620:2";
    private const string Offer = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\n";

    private static readonly CameraMediaPlaneOptions Plane = new()
    {
        Enabled = true,
        ControlAddress = new Uri("http://plane:9997"),
        SignallingAddress = new Uri("http://plane:8889"),
        Username = "reeve",
        IngestAddress = new Uri("http://replica:8080"),
        IngestSecret = "ingest-secret",
    };

    [Fact]
    public async Task A_refusal_is_logged_with_what_the_camera_said_not_just_its_category()
    {
        const string detail = "The camera at 3185573478079633620:2 has no allocated video stream to send.";
        var opener = Substitute.For<ICameraWebRtcSessionOpener>();
        opener.OpenAsync(Instance, SourceId, Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
                Arg.Any<CancellationToken>())
            .Returns(CameraWebRtcOpening.Refused(CameraEndReason.OutOfResources, detail));
        var logs = new List<string>();
        var controller = ControllerFor(opener, logs);

        var result = await controller.Negotiate(Instance, MediaPlaneIngestRoute.Reference(SourceId), CancellationToken.None);

        result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        logs.Should().ContainSingle(line => line.Contains("did not answer the plane"))
            .Which.Should().Contain("OutOfResources").And.Contain(detail);
    }

    private static CameraPlaneIngestController ControllerFor(ICameraWebRtcSessionOpener opener, List<string> logs)
    {
        var options = Options.Create(Plane);
        var negotiator = new MediaPlaneIngestNegotiator(opener, options, NullLogger<MediaPlaneIngestNegotiator>.Instance);
        var sessions = new MediaPlaneIngestSessions(Plane.IngestCapacity, NullLogger<MediaPlaneIngestSessions>.Instance);

        var path = MediaPlanePathNames.For(Instance, SourceId);
        var password = new MediaPlaneIngestCredential(Plane.IngestSecret!).PasswordFor(path);
        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization =
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{path}:{password}"));
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(Offer));

        return new CameraPlaneIngestController(options, negotiator, sessions, new ListLogger(logs))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private sealed class ListLogger(List<string> sink) : ILogger<CameraPlaneIngestController>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => sink.Add(formatter(state, exception));
    }
}
