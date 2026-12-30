using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Application.Devices;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Api.Tests.Controllers;

public sealed class CameraSnapshotTests
{
    private static readonly Guid Viewer = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Device = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Instance = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Uri Remux = new("http://remux.invalid:1984/");

    private readonly ICameraMediaAccess access = Substitute.For<ICameraMediaAccess>();
    private readonly ICameraMediaOriginResolver origins = Substitute.For<ICameraMediaOriginResolver>();
    private readonly CameraWorkload workload = new();
    private readonly MediaPlaneStillOrigins stills;

    public CameraSnapshotTests()
    {
        access.ResolveAsync(Viewer, Device, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Instance, "cam-1", DeviceType.Camera));
        origins.ResolveAsync(Instance, "cam-1", Arg.Any<CancellationToken>())
            .Returns(_ => new CameraMediaOrigin(Remux, "/api/frame.jpeg?src=cam", MseStreamPath: null));

        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetPlugin(Instance).Returns(Substitute.For<IReevePlugin>());
        var plane = Substitute.For<IMediaPlaneSettings>();
        plane.Current.Returns(new MediaPlaneSettings
        {
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            RemuxAddress = Remux,
            RtspAddress = new Uri("rtsp://plane.invalid:8554/"),
            Username = "reeve",
        });
        var stored = Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>();
        stored.TryGet().Returns(new StoredMediaPlaneSwitches(true, true, true));
        stills = new MediaPlaneStillOrigins(
            plugins, plane,
            new MediaPlaneSwitches(Substitute.For<IServiceScopeFactory>(), plane, Substitute.For<ISystemClock>(), stored),
            new FakeTimeProvider());
    }

    private async Task<int> PictureAsync()
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Viewer.ToString())], "test")),
        };
        var controller = new CameraMediaController(
            access,
            origins,
            stills,
            Substitute.For<ICameraViewerSlotGate>(),
            new CameraProxyClient(new HttpClient(workload), NullLogger<CameraProxyClient>.Instance),
            Substitute.For<ICameraWebRtcSessionOpener>(),
            NullLoggerFactory.Instance,
            Options.Create(new CameraMediaOptions()),
            Substitute.For<ICameraTransportObstacles>(),
            TimeProvider.System,
            Substitute.For<IViewerIceServers>(),
            new Reeve.Api.Hubs.CredentialConnectionRegistry())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var result = await controller.GetSnapshot(Device, CancellationToken.None);
        if (result is ObjectResult refused)
        {
            return refused.StatusCode ?? StatusCodes.Status200OK;
        }

        await result.ExecuteResultAsync(controller.ControllerContext);
        return http.Response.StatusCode;
    }

    private int Resolutions => origins.ReceivedCalls().Count();

    [Fact]
    public async Task Pictures_in_a_row_check_the_viewer_each_time_and_resolve_the_camera_once()
    {
        for (var picture = 0; picture < 10; picture++)
        {
            (await PictureAsync()).Should().Be(StatusCodes.Status200OK);
        }

        Resolutions.Should().Be(1);
        await access.Received(10).ResolveAsync(Viewer, Device, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_viewer_who_lost_access_gets_no_further_picture()
    {
        await PictureAsync();
        access.ResolveAsync(Viewer, Device, Arg.Any<CancellationToken>())
            .Returns<CameraMediaRoute?>(_ => throw new DeviceAccessDeniedException(Device));

        (await PictureAsync()).Should().Be(StatusCodes.Status403Forbidden);

        workload.Requests.Should().Be(1);
    }

    [Fact]
    public async Task A_closed_privacy_shutter_withholds_the_very_next_picture()
    {
        await PictureAsync();
        access.ResolveAsync(Viewer, Device, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Instance, "cam-1", DeviceType.Camera, CameraStillWithholding.PrivacyShutterClosed));

        (await PictureAsync()).Should().Be(StatusCodes.Status409Conflict);

        workload.Requests.Should().Be(1);
    }

    public static TheoryData<string> Failures => ["refused", "unreachable", "broken off", "empty"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_picture_that_did_not_arrive_has_the_next_one_resolve_the_camera_again(string failure)
    {
        await PictureAsync();
        workload.Answer = () => failure switch
        {
            "refused" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "empty" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) },
            "unreachable" => throw new HttpRequestException("connection refused"),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BreakingOffStream()) },
        };
        await Record.ExceptionAsync(PictureAsync);
        workload.Answer = CameraWorkload.APicture;

        (await PictureAsync()).Should().Be(StatusCodes.Status200OK);

        Resolutions.Should().Be(2);
    }

    private sealed class CameraWorkload : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public Func<HttpResponseMessage> Answer { get; set; } = APicture;

        public static HttpResponseMessage APicture() =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8]) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(Answer());
        }
    }

    private sealed class BreakingOffStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("the connection went away");
    }
}
