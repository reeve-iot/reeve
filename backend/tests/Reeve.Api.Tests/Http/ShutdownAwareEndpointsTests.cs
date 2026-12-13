using Reeve.Application.Cameras.MediaPlane;
using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Controllers;
using Reeve.Api.Http;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Tests.Shared;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Api.Tests.Http;

public sealed class ShutdownAwareEndpointsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    private static readonly Guid Instance = new("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private static byte[] FmpFourHead() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "Cameras", "fixtures", "go2rtc-fmp4-head.bin"));

    private static async Task ReadUntilAsync(WebSocket client, Func<WebSocketReceiveResult, bool> reached)
    {
        using var deadline = new CancellationTokenSource(Bound);
        var buffer = new byte[64 * 1024];
        while (!reached(await client.ReceiveAsync(buffer, deadline.Token)))
        {
        }
    }

    private static async Task SendTextAsync(WebSocket socket, string text)
    {
        using var deadline = new CancellationTokenSource(Bound);
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, deadline.Token);
    }

    private static IServiceProvider GatewayServices(
        StoppingHost host, IWorkloadSessionRegistry? registry = null, IWorkloadHandshakeRateLimiter? rateLimiter = null) =>
        host.Services(services =>
    {
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        services.AddSingleton(clock);
        services.AddSingleton(registry ?? Substitute.For<IWorkloadSessionRegistry>());
        services.AddSingleton(Substitute.For<IWorkloadSessionSink>());
        services.AddSingleton<Reeve.Application.Generations.IConfigActionRunner>(new FakeConfigActionRunner());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadObservationReplicationOptions()));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IWorkloadRegistrationFence>(
            sp => new WorkloadRegistrationFence(sp.GetRequiredService<TimeProvider>()));
        var observations = Substitute.For<IObservationSessionFactory>();
        observations.ReserveAsync(default, default, default, default).ReturnsForAnyArgs(call =>
            Task.FromResult(new ObservationRegistration(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), call.ArgAt<long>(2), null)));
        observations.CreateAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(Task.FromResult<IObservationSession>(NoObservationSession.Instance));
        services.AddSingleton(observations);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadGatewayOptions { ServerPingSeconds = 3600 }));
        services.AddSingleton(rateLimiter ?? Substitute.For<IWorkloadHandshakeRateLimiter>());
        var tokens = Substitute.For<IWorkloadTokenService>();
        tokens.ResolveAsync(GatewayRawToken, Arg.Any<CancellationToken>()).Returns(GatewayToken);
        services.AddSingleton(tokens);
    });

    private const string GatewayRawToken = "rwt_test";

    private static readonly WorkloadTokenInfo GatewayToken = new(Guid.NewGuid(), Instance, "rwt_pre", Now, null, null, IsActive: true);

    private static Task RunGatewaySessionAsync(HttpContext http, WebSocket server) =>
        WorkloadGatewayEndpoint.RunSessionForTestAsync(
            http,
            server,
            Instance,
            GatewayRawToken,
            GatewayToken,
            source: "test",
            CancellationToken.None);

    [Fact]
    public async Task An_established_workload_session_is_closed_going_away_when_the_host_stops()
    {
        var host = new StoppingHost();
        using var pair = new WebSocketPair();
        var registry = Substitute.For<IWorkloadSessionRegistry>();
        var http = new DefaultHttpContext { RequestServices = GatewayServices(host, registry) };
        var session = RunGatewaySessionAsync(http, pair.Server);
        await SendTextAsync(pair.Client, SessionProtocol.Serialize(SessionProtocol.CreateHello(
            new HelloFrame(Instance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1")))));
        await ReadUntilAsync(pair.Client, r => r.MessageType == WebSocketMessageType.Text);

        host.StopApplication();

        var close = await pair.AwaitServerCloseAsync(Bound);
        await session.WaitAsync(Bound);
        close.Status.Should().Be(WebSocketCloseStatus.EndpointUnavailable);
        await registry.Received().RemoveAsync(Instance, Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_workload_connection_that_has_not_said_hello_is_closed_going_away_when_the_host_stops()
    {
        var host = new StoppingHost();
        using var pair = new WebSocketPair();
        var registry = Substitute.For<IWorkloadSessionRegistry>();
        var rateLimiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        var http = new DefaultHttpContext { RequestServices = GatewayServices(host, registry, rateLimiter) };
        var session = RunGatewaySessionAsync(http, pair.Server);

        host.StopApplication();

        var close = await pair.AwaitServerCloseAsync(Bound);
        await session.WaitAsync(Bound);
        close.Status.Should().Be(WebSocketCloseStatus.EndpointUnavailable);
        await rateLimiter.Received().ReleaseAsync("test", Arg.Any<CancellationToken>());
        await registry.DidNotReceiveWithAnyArgs().RegisterAsync(default!, default);
    }

    [Fact]
    public async Task A_camera_fragmented_mp4_socket_is_closed_going_away_when_the_host_stops()
    {
        var host = new StoppingHost();
        using var pair = new WebSocketPair();
        var head = new Pipe();
        await head.Writer.WriteAsync(FmpFourHead());
        var content = new StreamContent(head.Reader.AsStream(leaveOpen: true));
        content.Headers.ContentType = new("video/mp4");
        var released = false;
        var result = new CameraSocketStreamResult(
            new CameraUpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }),
            new CameraMediaOptions(),
            new CameraViewerSlot(
                () => Task.FromResult(CameraSlotRenewalResult.Renewed),
                () => { released = true; return Task.CompletedTask; },
                TimeSpan.FromMinutes(5), TimeProvider.System),
            NullLogger.Instance);
        var http = AcceptingWebSocketFeature.Context(pair.Server, host.Services());
        var running = result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        await ReadUntilAsync(pair.Client, r => r.MessageType == WebSocketMessageType.Binary);

        host.StopApplication();

        var close = await pair.AwaitServerCloseAsync(Bound);
        await running.WaitAsync(Bound);
        close.Status.Should().Be(WebSocketCloseStatus.EndpointUnavailable);
        released.Should().BeTrue("the viewer slot goes back with the stream");
    }

    [Fact]
    public async Task A_camera_signalling_socket_is_closed_going_away_when_the_host_stops()
    {
        var host = new StoppingHost();
        using var pair = new WebSocketPair();
        var session = Substitute.For<ICameraWebRtcSession>();
        var opener = Substitute.For<ICameraWebRtcSessionOpener>();
        opener.OpenAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CameraWebRtcOpening.Open(session)));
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
            EmptyViewerIceServers(),
            Guid.NewGuid(),
            Guid.NewGuid());
        var http = AcceptingWebSocketFeature.Context(pair.Server, host.Services());
        var running = result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        await ReadUntilAsync(pair.Client, r => r.MessageType == WebSocketMessageType.Text);

        host.StopApplication();

        var close = await pair.AwaitServerCloseAsync(Bound);
        await running.WaitAsync(Bound);
        close.Status.Should().Be(WebSocketCloseStatus.EndpointUnavailable);
        released.Should().BeTrue("the viewer slot goes back with the negotiation");
    }

    private static CameraUpstreamResponse Upstream(Stream body, string contentType = "video/mp4")
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new(contentType);
        return new CameraUpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private static CameraViewerSlot Slot(Action onRelease) => new(
        () => Task.FromResult(CameraSlotRenewalResult.Renewed),
        () => { onRelease(); return Task.CompletedTask; },
        TimeSpan.FromMinutes(5), TimeProvider.System);

    private static IViewerIceServers EmptyViewerIceServers()
    {
        var servers = Substitute.For<IViewerIceServers>();
        servers.ForSessionAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<bool>())
            .Returns(Task.FromResult(new ViewerIceServers([], "all")));
        return servers;
    }

    private static Task ExecuteAsync(IActionResult result, HttpContext http) =>
        result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));

    [Fact]
    public async Task A_live_camera_stream_ends_when_the_host_stops()
    {
        var host = new StoppingHost();
        var body = new Pipe();
        await body.Writer.WriteAsync(new byte[] { 1, 2, 3 });
        var released = false;
        var result = new CameraStreamResult(
            Upstream(body.Reader.AsStream(leaveOpen: true)), CameraMediaKind.Video, Slot(() => released = true), endsOnShutdown: true);
        var http = new DefaultHttpContext { RequestServices = host.Services() };
        var written = new FirstWriteSignalStream();
        http.Response.Body = written;
        var running = ExecuteAsync(result, http);
        await written.FirstWrite.WaitAsync(Bound);

        host.StopApplication();

        await running.WaitAsync(Bound);
        released.Should().BeTrue("the viewer slot goes back with the stream");
    }

    [Fact]
    public async Task A_live_camera_stream_cut_by_the_host_stopping_is_aborted_not_finished()
    {
        var host = new StoppingHost();
        var body = new Pipe();
        await body.Writer.WriteAsync(new byte[] { 1, 2, 3 });
        var response = new ResponseCutRecorder();
        var http = response.Context(host.Services());
        var written = new FirstWriteSignalStream();
        http.Response.Body = written;
        var running = ExecuteAsync(
            new CameraStreamResult(Upstream(body.Reader.AsStream(leaveOpen: true)), CameraMediaKind.Video, endsOnShutdown: true), http);
        await written.FirstWrite.WaitAsync(Bound);
        response.Started = true;

        host.StopApplication();

        await running.WaitAsync(Bound);
        response.Aborted.Should().BeTrue();
    }

    [Fact]
    public async Task A_live_camera_stream_stopped_before_it_sends_anything_answers_unavailable()
    {
        var host = new StoppingHost();
        var body = new Pipe();
        var http = new DefaultHttpContext { RequestServices = host.Services() };
        http.Response.Body = new MemoryStream();
        var running = ExecuteAsync(
            new CameraStreamResult(Upstream(body.Reader.AsStream(leaveOpen: true)), CameraMediaKind.Video, endsOnShutdown: true), http);

        host.StopApplication();

        await running.WaitAsync(Bound);
        http.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        http.Response.ContentType.Should().BeNull("the empty 503 is not the camera's video");
    }

    [Fact]
    public async Task A_bounded_camera_download_in_flight_when_the_host_stops_is_delivered_in_full()
    {
        var host = new StoppingHost();
        var body = new Pipe();
        await body.Writer.WriteAsync(new byte[] { 1, 2, 3 });
        var response = new ResponseCutRecorder();
        var http = response.Context(host.Services());
        var written = new FirstWriteSignalStream();
        http.Response.Body = written;
        var running = ExecuteAsync(new CameraStreamResult(Upstream(body.Reader.AsStream(leaveOpen: true), "video/mp4"), CameraMediaKind.Video), http);
        await written.FirstWrite.WaitAsync(Bound);
        response.Started = true;

        host.StopApplication();
        await body.Writer.WriteAsync(new byte[] { 4, 5, 6 });
        await body.Writer.CompleteAsync();

        await running.WaitAsync(Bound);
        written.ToArray().Should().Equal(1, 2, 3, 4, 5, 6);
        response.Aborted.Should().BeFalse();
    }

    private static async Task<CameraWebRtcOpening> NeverOpensAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("Only the cancellation ends this wait.");
    }

    [Fact]
    public async Task A_camera_signalling_request_stopped_before_the_upgrade_answers_unavailable()
    {
        var host = new StoppingHost();
        var opener = Substitute.For<ICameraWebRtcSessionOpener>();
        opener.OpenAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(), Arg.Any<CancellationToken>())
            .Returns(call => NeverOpensAsync(call.ArgAt<CancellationToken>(4)));
        var result = new CameraWebRtcSocketResult(
            new CameraMediaRoute(Instance, "cam-1", DeviceType.Camera),
            new CameraWebRtcSessionOptions(),
            opener,
            Slot(() => { }),
            NullLogger.Instance,
            EmptyViewerIceServers(),
            Guid.NewGuid(),
            Guid.NewGuid());
        var http = new DefaultHttpContext { RequestServices = host.Services() };
        var running = ExecuteAsync(result, http);

        host.StopApplication();

        await running.WaitAsync(Bound);
        http.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    private sealed class LiveCameraHandler(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(body);
            content.Headers.ContentType = new("video/mp4");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task The_controllers_progressive_stream_ends_when_the_host_stops()
    {
        var host = new StoppingHost();
        var body = new Pipe();
        await body.Writer.WriteAsync(new byte[] { 1, 2, 3 });
        var viewer = Guid.NewGuid();
        var device = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(viewer, device, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Instance, "cam-1", DeviceType.Camera));
        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Instance, "cam-1", Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://camera-workload:1985"), "/media/snapshot", "/media/stream.mp4"));
        var slots = Substitute.For<ICameraViewerSlotGate>();
        slots.RenewInterval.Returns(TimeSpan.FromMinutes(5));
        slots.TryAcquireAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        var controller = new CameraMediaController(
            access,
            origins,
            slots,
            new CameraProxyClient(
                new HttpClient(new LiveCameraHandler(body.Reader.AsStream(leaveOpen: true))),
                NullLogger<CameraProxyClient>.Instance),
            Substitute.For<ICameraWebRtcSessionOpener>(),
            NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(new CameraMediaOptions()),
            Substitute.For<ICameraTransportObstacles>(),
            TimeProvider.System,
            EmptyViewerIceServers(),
            new Reeve.Api.Hubs.CredentialConnectionRegistry())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                        [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, viewer.ToString())],
                        "test")),
                },
            },
        };
        var result = await controller.GetMseStream(device, CancellationToken.None);
        var http = new DefaultHttpContext { RequestServices = host.Services() };
        var written = new FirstWriteSignalStream();
        http.Response.Body = written;
        var running = ExecuteAsync(result, http);
        await written.FirstWrite.WaitAsync(Bound);

        host.StopApplication();

        await running.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_close_that_cannot_be_sent_does_not_hold_the_request_open()
    {
        var host = new StoppingHost();
        using var pair = new WebSocketPair();
        var http = new DefaultHttpContext { RequestServices = host.Services() };
        using var sendLock = new SemaphoreSlim(1, 1);
        await sendLock.WaitAsync();
        using var scope = http.CloseSocketOnShutdown(pair.Server, sendLock, "going away", TimeSpan.FromMilliseconds(200));

        host.StopApplication();

        await Task.Delay(Timeout.Infinite, scope.Token).ContinueWith(_ => { }).WaitAsync(Bound);
        scope.Token.IsCancellationRequested.Should().BeTrue();
    }
}
