using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneStillOriginsTests
{
    private static readonly Guid Instance = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private const string Camera = "cam-1";

    public interface IPlanePlugin : IReevePlugin, ICameraPlaneIngestSource;

    private readonly FakeTimeProvider clock = new();
    private readonly FixedMediaPlaneSettings plane = new(APlane());
    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly IFeatureConfig<StoredMediaPlaneSwitches> stored = Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>();
    private readonly ICameraMediaOriginResolver origins = Substitute.For<ICameraMediaOriginResolver>();
    private readonly MediaPlaneSwitches switches;
    private readonly MediaPlaneStillOrigins stills;

    public MediaPlaneStillOriginsTests()
    {
        plugins.GetPlugin(Instance).Returns(Substitute.For<IReevePlugin>());
        stored.TryGet().Returns(new StoredMediaPlaneSwitches(true, true, true));
        origins.ResolveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => OnThePlane());
        switches = new MediaPlaneSwitches(
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(), plane,
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(), stored);
        stills = new MediaPlaneStillOrigins(plugins, plane, switches, clock);
    }

    private static MediaPlaneSettings APlane() => new()
    {
        ControlAddress = new Uri("http://plane.invalid:9997/"),
        SignallingAddress = new Uri("http://plane.invalid:8889/"),
        RemuxAddress = new Uri("http://remux.invalid:1984/"),
        RtspAddress = new Uri("rtsp://plane.invalid:8554/"),
        Username = "reeve",
        Password = "plane-password",
    };

    private static CameraMediaOrigin OnThePlane() =>
        new(new Uri("http://remux.invalid:1984/"), "/api/frame.jpeg?src=cam", MseStreamPath: null);

    private Task<CameraMediaOrigin?> PictureAsync(string camera = Camera, ICameraMediaOriginResolver? resolver = null) =>
        stills.ResolveAsync(resolver ?? origins, Instance, camera, CancellationToken.None);

    private int Resolutions => origins.ReceivedCalls().Count();

    [Fact]
    public async Task A_picture_a_second_resolves_the_camera_once_a_minute()
    {
        for (var second = 0; second < 180; second++)
        {
            (await PictureAsync()).Should().NotBeNull();
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Resolutions.Should().Be(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_pictures_after_the_first_ask_neither_the_plugin_nor_the_plane(bool dialledByThePlane)
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult<CameraPlaneIngest?>(
            CameraPlaneIngest.Pull(new Uri("rtsp://192.0.2.10:554/stream"), "viewer", "a-camera-password")));
        plugins.GetPlugin(Instance).Returns(plugin);
        var cluster = new Cluster { HeldOpen = dialledByThePlane };
        var resolver = AResolver(cluster);
        await PictureAsync(resolver: resolver);
        var requestsOfTheFirst = cluster.Requests;

        for (var second = 1; second < 60; second++)
        {
            (await PictureAsync(resolver: resolver))!.BaseUri.Should().Be(plane.Current.RemuxAddress);
        }

        requestsOfTheFirst.Should().BePositive();
        cluster.Requests.Should().Be(requestsOfTheFirst);
        await plugin.Received(1).GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_picture_that_failed_has_the_next_one_resolve_the_camera_again()
    {
        var failed = await PictureAsync();

        stills.Forget(Instance, Camera, failed!);
        await PictureAsync();

        Resolutions.Should().Be(2);
    }

    [Fact]
    public async Task A_late_failure_of_an_earlier_origin_leaves_the_one_resolved_since()
    {
        var earlier = await PictureAsync();
        clock.Advance(MediaPlaneStillOrigins.Lifetime);
        await PictureAsync();

        stills.Forget(Instance, Camera, earlier!);
        await PictureAsync();

        Resolutions.Should().Be(2);
    }

    [Fact]
    public async Task A_plugin_that_was_started_again_is_asked_at_once()
    {
        await PictureAsync();

        plugins.GetPlugin(Instance).Returns(Substitute.For<IReevePlugin>());
        await PictureAsync();

        Resolutions.Should().Be(2);
    }

    [Fact]
    public async Task A_stopped_plugin_serves_no_remembered_picture()
    {
        await PictureAsync();

        plugins.GetPlugin(Instance).Returns((IReevePlugin?)null);
        origins.ResolveAsync(Instance, Camera, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);

        (await PictureAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_changed_plane_is_used_at_once()
    {
        await PictureAsync();

        plane.Current = APlane();
        await PictureAsync();

        Resolutions.Should().Be(2);
    }

    [Fact]
    public async Task A_switch_turned_off_counts_for_the_next_picture()
    {
        await PictureAsync();

        stored.TryGet().Returns(new StoredMediaPlaneSwitches(true, false, true));
        await PictureAsync();

        Resolutions.Should().Be(2);
    }

    [Fact]
    public async Task An_origin_the_plugin_gave_is_asked_for_with_every_picture()
    {
        origins.ResolveAsync(Instance, Camera, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://camera.invalid/"), "/still.jpg?token=once", MseStreamPath: null));

        await PictureAsync();
        await PictureAsync();

        Resolutions.Should().Be(2);
    }

    [Fact]
    public async Task Each_camera_has_an_origin_of_its_own()
    {
        var first = await PictureAsync("cam-1");
        var second = await PictureAsync("cam-2");

        second.Should().NotBeSameAs(first);
        (await PictureAsync("cam-1")).Should().BeSameAs(first);
    }

    private MediaPlaneCameraMediaOriginResolver AResolver(Cluster cluster)
    {
        var http = new HttpClient(cluster);
        return new MediaPlaneCameraMediaOriginResolver(
            Substitute.For<ICameraMediaOriginResolver>(),
            new MediaPlaneCameraPaths(
                plugins,
                new MediaMtxControlClient(
                    http, plane, new MediaPlaneAddRefusals(clock), new MediaPlaneUnreadyPaths(clock),
                    new MediaPlaneRegisteredCredentials(), NullLogger<MediaMtxControlClient>.Instance),
                plane,
                MediaPlaneCameraPathsTests.NoPeers(),
                NullLogger<MediaPlaneCameraPaths>.Instance),
            new Go2RtcRemuxClient(http, plane, NullLogger<Go2RtcRemuxClient>.Instance),
            new MediaPlaneCameraCodecs(),
            plane,
            switches,
            NullLogger<MediaPlaneCameraMediaOriginResolver>.Instance);
    }

    private sealed class Cluster : HttpMessageHandler
    {
        public bool HeldOpen { get; init; }

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var hold = HeldOpen ? "false" : "true";
            var held = "{\"source\":\"rtsp://<redacted>:<redacted>@192.0.2.10:554/stream\",\"sourceOnDemand\":" + hold
                + ",\"ready\":true,\"tracks2\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(held) });
        }
    }
}
