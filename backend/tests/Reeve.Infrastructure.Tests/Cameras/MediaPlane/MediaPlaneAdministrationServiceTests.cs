using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public sealed class MediaPlaneAdministrationServiceTests : IDisposable
{
    private static readonly Guid Actor = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static readonly Guid Instance = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly DateTimeOffset Now = new(2026, 9, 8, 12, 0, 0, TimeSpan.Zero);

    private const string ProbeRoute = "/api/ffmpeg/hardware";

    private sealed class PlaneApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public List<string> Registered { get; } = [];

        public List<MediaMtxLivePath> Live { get; } = [];

        public int WebRtcSessions { get; set; }

        public int RtspReaders { get; set; }

        public bool Answers { get; set; } = true;

        public bool Wedged { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var route = request.RequestUri!.AbsolutePath;

            lock (Requests)
            {
                Requests.Add(route);
            }

            if (Wedged)
            {
                return Task.FromException<HttpResponseMessage>(
                    new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));
            }

            if (!Answers)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            if (route.EndsWith("/config/paths/list", StringComparison.Ordinal))
            {
                return Task.FromResult(Listing(Registered.Select(name => (object)new { name })));
            }

            if (route.EndsWith("/v3/paths/list", StringComparison.Ordinal))
            {
                return Task.FromResult(Listing(Live.Select(path => (object)new
                {
                    name = path.Name,
                    ready = path.Ready,
                    readyTime = path.ReadySince?.ToString("O"),
                    tracks = path.VideoCodec is null ? Array.Empty<string>() : [path.VideoCodec],
                    tracks2 = path.VideoCodec is null
                        ? Array.Empty<object>()
                        : [new { codec = path.VideoCodec, codecProps = new { width = 1920, height = 1080 } }],
                    readers = Enumerable.Range(0, path.Readers).Select(_ => new { type = "webRTCSession" }),
                    bytesReceived = path.BytesReceived,
                    bytesSent = path.BytesSent,
                })));
            }

            if (route.EndsWith("/webrtcsessions/list", StringComparison.Ordinal))
            {
                return Task.FromResult(Counting(WebRtcSessions));
            }

            if (route.EndsWith("/rtspsessions/list", StringComparison.Ordinal))
            {
                return Task.FromResult(Counting(RtspReaders));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Listing(IEnumerable<object> items)
        {
            var all = items.ToList();
            return Json(new { itemCount = all.Count, pageCount = all.Count == 0 ? 0 : 1, items = all });
        }

        private static HttpResponseMessage Counting(int total) =>
            Json(new { itemCount = total, pageCount = 0, items = Array.Empty<object>() });

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    private sealed class RemuxApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public Dictionary<string, string?> Streams { get; } = [];

        public List<(string Url, string Name)> Probe { get; } = [];

        public bool Answers { get; set; } = true;

        public bool Wedged { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var route = request.RequestUri!.AbsolutePath;

            lock (Requests)
            {
                Requests.Add(route);
            }

            if (Wedged)
            {
                return Task.FromException<HttpResponseMessage>(
                    new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));
            }

            if (!Answers)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            if (route.EndsWith(ProbeRoute, StringComparison.Ordinal))
            {
                return Task.FromResult(Json(new
                {
                    sources = Probe.Select(entry => new { url = entry.Url, name = entry.Name }),
                }));
            }

            return Task.FromResult(Json(Streams.ToDictionary(
                entry => entry.Key,
                entry => new { producers = Producers(entry.Value) })));
        }

        private static object[] Producers(string? source) =>
            source is null ? []
            : source.StartsWith("ffmpeg:", StringComparison.Ordinal) ? [Dialled(source)]
            : [new { url = source }];

        private static object Dialled(string expression)
        {
            var parts = expression["ffmpeg:".Length..].Split('#');
            var hardware = parts
                .FirstOrDefault(part => part.StartsWith("hardware=", StringComparison.Ordinal))?["hardware=".Length..];
            var accelerator = string.IsNullOrEmpty(hardware) ? string.Empty : $" -hwaccel {hardware}";
            return new
            {
                url = parts[0],
                source = $"exec:ffmpeg{accelerator} -i {parts[0]} -c:v h264 -f rtsp rtsp://127.0.0.1:8654/x",
            };
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    private readonly List<ReeveDbContext> databases = [];

    public void Dispose()
    {
        foreach (var database in databases)
        {
            database.Dispose();
        }
    }

    private ReeveDbContext Database()
    {
        var database = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        databases.Add(database);
        return database;
    }

    private static CameraMediaPlaneOptions ADeployedPlane(
        TimeSpan? planeReadTimeout = null, int? ingestCapacity = null) =>
        new()
        {
            Enabled = true,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            RemuxAddress = new Uri("http://remux.invalid:1984/"),
            RtspAddress = new Uri("rtsp://plane.invalid:8554/"),
            PlaneReadTimeout = planeReadTimeout ?? TimeSpan.FromSeconds(10),
            IngestCapacity = ingestCapacity ?? 32,
        };

    private MediaPlaneAdministrationService Service(
        IAuthorizationService? authorization = null,
        CameraMediaPlaneOptions? options = null,
        PlaneApi? plane = null,
        RemuxApi? remux = null,
        ReeveDbContext? database = null,
        StoredMediaPlaneSwitches? asked = null,
        IAuditWriter? audit = null,
        IViewerNegotiationStore? negotiations = null)
    {
        var settings = Options.Create(options ?? ADeployedPlane());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);

        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Development");

        return new MediaPlaneAdministrationService(
            authorization ?? Substitute.For<IAuthorizationService>(),
            new MediaMtxControlClient(
                new HttpClient(plane ?? new PlaneApi()),
                settings,
                new MediaPlaneAddRefusals(TimeProvider.System),
                new MediaPlaneUnreadyPaths(TimeProvider.System),
                new MediaPlaneRegisteredCredentials(),
                NullLogger<MediaMtxControlClient>.Instance),
            new Go2RtcRemuxClient(
                new HttpClient(remux ?? new RemuxApi()),
                settings,
                NullLogger<Go2RtcRemuxClient>.Instance),
            new MediaPlaneHardwareProbeCache(new MemoryCache(new MemoryCacheOptions()), clock, environment),
            new MediaPlaneIngestSessions(
                settings.Value.IngestCapacity, NullLogger<MediaPlaneIngestSessions>.Instance),
            MediaPlaneSwitchesTests.Over(
                settings.Value, asked ?? new StoredMediaPlaneSwitches(true, true, true)),
            audit ?? Substitute.For<IAuditWriter>(),
            database ?? Database(),
            negotiations ?? Substitute.For<IViewerNegotiationStore>(),
            settings,
            clock);
    }

    private ReeveDbContext ACamera(string externalId, string friendlyName)
    {
        var database = Database();
        var source = new DeviceSource(Instance, externalId, "camera", null, Now);
        database.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "camera", friendlyName, null, source, Now));
        database.SaveChanges();
        return database;
    }

    [Fact]
    public async Task Status_requires_the_view_permission()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization
            .EnsurePermissionAsync(Actor, PermissionCodes.CamerasMediaView, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var act = () => Service(authorization: authorization).GetStatusAsync(Actor, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task Cameras_requires_the_view_permission()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization
            .EnsurePermissionAsync(Actor, PermissionCodes.CamerasMediaView, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var act = () => Service(authorization: authorization).GetCamerasAsync(Actor, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task Hardware_requires_the_view_permission()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization
            .EnsurePermissionAsync(Actor, PermissionCodes.CamerasMediaView, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var act = () => Service(authorization: authorization).GetHardwareAsync(Actor, false, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task A_refused_caller_never_reaches_the_plane()
    {
        var plane = new PlaneApi();
        var remux = new RemuxApi();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization
            .EnsurePermissionAsync(Actor, PermissionCodes.CamerasMediaView, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var act = () => Service(authorization: authorization, plane: plane, remux: remux)
            .GetStatusAsync(Actor, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        plane.Requests.Should().BeEmpty();
        remux.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_half_configured_plane_reports_what_is_missing_rather_than_an_error()
    {
        var options = new CameraMediaPlaneOptions
        {
            Enabled = true,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
        };

        var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

        status.Deployment.PlaneConfigured.Should().BeFalse();
        status.Deployment.MissingSettings.Should().Contain("Cameras:MediaPlane:SignallingAddress");
        status.Deployment.MissingSettings.Should().Contain("Cameras:MediaPlane:Username");
    }

    [Fact]
    public async Task A_plane_that_is_not_deployed_is_never_dialled()
    {
        var plane = new PlaneApi();
        var remux = new RemuxApi();
        var options = new CameraMediaPlaneOptions { Enabled = false };

        var status = await Service(options: options, plane: plane, remux: remux)
            .GetStatusAsync(Actor, CancellationToken.None);

        plane.Requests.Should().BeEmpty();
        remux.Requests.Should().BeEmpty();
        status.ControlApiReachable.Should().BeFalse();
        status.RemuxReachable.Should().BeFalse();
        status.Aggregates.RegisteredPaths.Should().Be(0);
        status.Aggregates.WebRtcSessions.Should().Be(0);
    }

    [Fact]
    public async Task A_plane_switched_off_with_every_address_set_is_never_dialled_by_any_read()
    {
        var plane = new PlaneApi();
        var remux = new RemuxApi();
        var options = new CameraMediaPlaneOptions
        {
            Enabled = false,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            RemuxAddress = new Uri("http://remux.invalid:1984/"),
            RtspAddress = new Uri("rtsp://plane.invalid:8554/"),
            IngestAddress = new Uri("http://reeve.invalid:8080/"),
            IngestSecret = "a-secret",
        };
        var service = Service(options: options, plane: plane, remux: remux);

        await service.GetStatusAsync(Actor, CancellationToken.None);
        await service.GetCamerasAsync(Actor, CancellationToken.None);
        await service.GetHardwareAsync(Actor, true, CancellationToken.None);

        plane.Requests.Should().BeEmpty();
        remux.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_configured_plane_without_a_remux_names_the_remux_settings()
    {
        var options = new CameraMediaPlaneOptions
        {
            Enabled = true,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
        };

        var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

        status.Deployment.PlaneConfigured.Should().BeTrue();
        status.Deployment.RemuxConfigured.Should().BeFalse();
        status.Deployment.ServesIngest.Should().BeFalse();
        status.Deployment.MissingSettings.Should().Equal(
            "Cameras:MediaPlane:RemuxAddress",
            "Cameras:MediaPlane:RtspAddress",
            "Cameras:MediaPlane:IngestAddress",
            "Cameras:MediaPlane:IngestSecret");
    }

    [Fact]
    public async Task A_fully_configured_plane_is_missing_nothing()
    {
        var options = new CameraMediaPlaneOptions
        {
            Enabled = true,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            RemuxAddress = new Uri("http://remux.invalid:1984/"),
            RtspAddress = new Uri("rtsp://plane.invalid:8554/"),
            IngestAddress = new Uri("http://reeve.invalid:8080/"),
            IngestSecret = "a-secret",
        };

        var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

        status.Deployment.MissingSettings.Should().BeEmpty();
        status.Deployment.ServesIngest.Should().BeTrue();
    }

    [Fact]
    public async Task A_plane_that_is_switched_off_names_the_setting_that_would_deploy_it()
    {
        var options = new CameraMediaPlaneOptions
        {
            Enabled = false,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
        };

        var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

        status.Deployment.PlaneConfigured.Should().BeFalse();
        status.Deployment.MissingSettings.Should().NotBeEmpty();
        status.Deployment.MissingSettings.Should().Equal("Cameras:MediaPlane:Enabled");
    }

    [Fact]
    public async Task A_plane_that_is_not_configured_always_names_something_to_set()
    {
        CameraMediaPlaneOptions[] notConfigured =
        [
            new()
            {
                Enabled = false,
                ControlAddress = new Uri("http://plane.invalid:9997/"),
                SignallingAddress = new Uri("http://plane.invalid:8889/"),
                Username = "reeve",
            },
            new()
            {
                Enabled = true,
                ControlAddress = new Uri("http://plane.invalid:9997/"),
                Username = "reeve",
            },
        ];

        foreach (var options in notConfigured)
        {
            var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

            status.Deployment.PlaneConfigured.Should().BeFalse();
            status.Deployment.MissingSettings.Should().NotBeEmpty(
                "an operator told the plane is not configured has to be told what to set");
        }
    }

    [Fact]
    public async Task The_timeout_ladder_is_reported_as_the_three_numbers_it_derives_to()
    {
        var options = ADeployedPlane(planeReadTimeout: TimeSpan.FromSeconds(10));

        var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

        status.Timeouts.PlaneReadTimeoutSeconds.Should().Be(10);
        status.Timeouts.IngestBudgetSeconds.Should().Be(8);
        status.Timeouts.WhepWaitSeconds.Should().Be(12);
    }

    [Fact]
    public async Task The_ingest_figure_is_reported_against_this_replicas_capacity()
    {
        var options = ADeployedPlane(ingestCapacity: 32);

        var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

        status.Aggregates.IngestCapacityOnThisReplica.Should().Be(32);
        status.Aggregates.IngestSessionsOnThisReplica.Should().Be(0);
    }

    [Fact]
    public async Task The_aggregates_come_from_the_plane_and_the_remux()
    {
        var plane = new PlaneApi { WebRtcSessions = 3, RtspReaders = 2 };
        plane.Registered.AddRange(["reeve-a", "reeve-b"]);
        var remux = new RemuxApi();
        remux.Streams["reeve-a"] = "ffmpeg:rtsp://plane.invalid/reeve-a#video=h264#hardware=vaapi";
        remux.Streams["reeve-b"] = "rtsp://plane.invalid/reeve-b";

        var status = await Service(plane: plane, remux: remux).GetStatusAsync(Actor, CancellationToken.None);

        status.Aggregates.RegisteredPaths.Should().Be(2);
        status.Aggregates.WebRtcSessions.Should().Be(3);
        status.Aggregates.RtspReaders.Should().Be(2);
        status.Aggregates.TranscodedStreams.Should().Be(1);
        status.ControlApiReachable.Should().BeTrue();
        status.RemuxReachable.Should().BeTrue();
    }

    [Fact]
    public async Task A_deployed_plane_that_does_not_answer_is_reported_unreachable()
    {
        var plane = new PlaneApi { Answers = false };
        var remux = new RemuxApi { Answers = false };

        var status = await Service(plane: plane, remux: remux).GetStatusAsync(Actor, CancellationToken.None);

        status.Deployment.PlaneConfigured.Should().BeTrue();
        status.ControlApiReachable.Should().BeFalse();
        status.RemuxReachable.Should().BeFalse();
        status.Aggregates.WebRtcSessions.Should().Be(0);
        status.Aggregates.RtspReaders.Should().Be(0);
    }

    [Fact]
    public async Task A_deployed_plane_that_times_out_is_reported_unreachable()
    {
        var plane = new PlaneApi { Wedged = true };
        var remux = new RemuxApi { Wedged = true };

        var status = await Service(plane: plane, remux: remux).GetStatusAsync(Actor, CancellationToken.None);

        status.Deployment.PlaneConfigured.Should().BeTrue();
        status.ControlApiReachable.Should().BeFalse();
        status.RemuxReachable.Should().BeFalse();
        status.Aggregates.RegisteredPaths.Should().Be(0);
        status.Aggregates.WebRtcSessions.Should().Be(0);
    }

    [Fact]
    public async Task A_deployed_plane_that_times_out_lists_no_cameras_rather_than_failing_the_read()
    {
        var plane = new PlaneApi { Wedged = true };
        var remux = new RemuxApi { Wedged = true };

        var cameras = await Service(plane: plane, remux: remux).GetCamerasAsync(Actor, CancellationToken.None);

        cameras.Cameras.Should().BeEmpty();
        cameras.OrphanPaths.Should().BeEmpty();
        plane.Requests.Should().NotBeEmpty("the plane is deployed, so the read was attempted");
    }

    [Fact]
    public async Task The_switches_are_declared_on_and_effective_only_where_the_deployment_serves_them()
    {
        var options = new CameraMediaPlaneOptions
        {
            Enabled = true,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
        };

        var status = await Service(options: options).GetStatusAsync(Actor, CancellationToken.None);

        status.Switches.WebRtc.Declared.Should().BeTrue();
        status.Switches.WebRtc.Effective.Should().BeTrue();
        status.Switches.WebRtc.DisabledReason.Should().BeNull();
        status.Switches.Fmp4.Effective.Should().BeFalse();
        status.Switches.Fmp4.DisabledReason.Should().NotBeNull();
        status.Switches.Transcoding.Effective.Should().BeFalse();
        status.Switches.Transcoding.DisabledReason.Should().NotBeNull();
    }

    [Fact]
    public async Task A_rung_the_operator_switched_off_reads_as_asked_for_rather_than_as_undeployed()
    {
        var status = await Service(asked: new StoredMediaPlaneSwitches(false, true, true))
            .GetStatusAsync(Actor, CancellationToken.None);

        status.Switches.WebRtc.Declared.Should().BeFalse();
        status.Switches.WebRtc.Effective.Should().BeFalse();
        status.Switches.WebRtc.DisabledReason.Should()
            .BeNull("the deployment renders this rung; an operator is what turned it off");
    }

    [Fact]
    public async Task With_no_plane_deployed_the_page_still_shows_what_the_operator_asked_for()
    {
        var status = await Service(options: new CameraMediaPlaneOptions())
            .GetStatusAsync(Actor, CancellationToken.None);

        status.Switches.WebRtc.Declared.Should().BeTrue();
        status.Switches.WebRtc.Effective.Should().BeFalse();
        status.Switches.WebRtc.DisabledReason.Should().NotBeNull();
    }

    [Fact]
    public async Task Saving_switches_requires_the_manage_permission_on_top_of_view()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization
            .EnsurePermissionAsync(Actor, PermissionCodes.CamerasMediaManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var act = () => Service(authorization: authorization).UpdateSwitchesAsync(
            Actor, new UpdateMediaPlaneSwitchesRequest(false, true, true), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task A_view_only_holder_never_reaches_the_audit_log()
    {
        var audit = Substitute.For<IAuditWriter>();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization
            .EnsurePermissionAsync(Actor, PermissionCodes.CamerasMediaManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var act = () => Service(authorization: authorization, audit: audit).UpdateSwitchesAsync(
            Actor, new UpdateMediaPlaneSwitchesRequest(false, false, false), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        await audit.DidNotReceive().WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_switch_change_is_audited()
    {
        var audit = Substitute.For<IAuditWriter>();

        await Service(audit: audit).UpdateSwitchesAsync(
            Actor, new UpdateMediaPlaneSwitchesRequest(false, true, true), CancellationToken.None);

        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry =>
                entry.ActorUserId == Actor
                && entry.Action == "cameras.media-plane.switches-changed"
                && entry.EntityType == "cameras"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_audit_entry_names_which_rungs_were_asked_for()
    {
        var audit = Substitute.For<IAuditWriter>();

        await Service(audit: audit).UpdateSwitchesAsync(
            Actor, new UpdateMediaPlaneSwitchesRequest(false, true, false), CancellationToken.None);

        var entry = audit.ReceivedCalls()
            .Select(call => call.GetArguments()[0]).OfType<AuditEntry>().Single();
        JsonSerializer.Serialize(entry.Metadata).Should().Be(
            """{"webRtcEnabled":false,"fmp4Enabled":true,"transcodingEnabled":false}""");
    }

    [Fact]
    public async Task Saving_answers_with_what_the_deployment_narrowed_the_request_to()
    {
        var options = new CameraMediaPlaneOptions
        {
            Enabled = true,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
        };

        var status = await Service(options: options).UpdateSwitchesAsync(
            Actor, new UpdateMediaPlaneSwitchesRequest(true, true, true), CancellationToken.None);

        status.Switches.Fmp4.Declared.Should().BeTrue();
        status.Switches.Fmp4.Effective.Should().BeFalse("no remux is deployed to serve it");
        status.Switches.Fmp4.DisabledReason.Should().NotBeNull();
    }

    [Fact]
    public async Task A_live_path_becomes_a_row_when_its_camera_is_found_and_an_orphan_when_it_is_not()
    {
        var database = ACamera("front-door", "Front door");
        var known = MediaPlanePathNames.For(Instance, "front-door");
        var plane = new PlaneApi();
        plane.Live.Add(new MediaMtxLivePath(known, true, Now, "H264", 2, 4096, 8192));
        plane.Live.Add(new MediaMtxLivePath("reeve-orphaned-path", true, null, "H265", 0, 0, 0));

        var cameras = await Service(plane: plane, database: database)
            .GetCamerasAsync(Actor, CancellationToken.None);

        cameras.Cameras.Should().ContainSingle();
        var row = cameras.Cameras[0];
        row.Path.Should().Be(known);
        row.DeviceName.Should().Be("Front door");
        row.DeviceId.Should().NotBeEmpty();
        row.PublishedVideoCodec.Should().Be("H264");
        row.Ready.Should().BeTrue();
        row.Readers.Should().Be(2);
        row.BytesReceived.Should().Be(4096);
        row.BytesSent.Should().Be(8192);
        cameras.OrphanPaths.Should().Equal("reeve-orphaned-path");
    }

    [Fact]
    public async Task A_path_this_backend_never_created_is_listed_among_the_orphans()
    {
        var plane = new PlaneApi();
        plane.Live.Add(new MediaMtxLivePath("all_others", true, null, null, 0, 0, 0));

        var cameras = await Service(plane: plane).GetCamerasAsync(Actor, CancellationToken.None);

        cameras.OrphanPaths.Should().Equal("all_others");
    }

    [Fact]
    public async Task A_row_carries_the_transcode_facts_of_the_remux_stream_with_its_name()
    {
        var database = ACamera("front-door", "Front door");
        var known = MediaPlanePathNames.For(Instance, "front-door");
        var plane = new PlaneApi();
        plane.Live.Add(new MediaMtxLivePath(known, true, Now, "H265", 1, 0, 0));
        var remux = new RemuxApi();
        remux.Streams[known] = $"ffmpeg:rtsp://plane.invalid/{known}#video=h264#hardware=vaapi";

        var cameras = await Service(plane: plane, remux: remux, database: database)
            .GetCamerasAsync(Actor, CancellationToken.None);

        cameras.Cameras.Should().ContainSingle();
        cameras.Cameras[0].Transcoded.Should().BeTrue();
        cameras.Cameras[0].TranscodeHardware.Should().Be("vaapi");
    }

    [Fact]
    public async Task A_row_the_remux_holds_no_stream_for_is_not_transcoded()
    {
        var database = ACamera("front-door", "Front door");
        var known = MediaPlanePathNames.For(Instance, "front-door");
        var plane = new PlaneApi();
        plane.Live.Add(new MediaMtxLivePath(known, true, Now, "H264", 0, 0, 0));

        var cameras = await Service(plane: plane, database: database)
            .GetCamerasAsync(Actor, CancellationToken.None);

        cameras.Cameras.Should().ContainSingle();
        cameras.Cameras[0].Transcoded.Should().BeFalse();
        cameras.Cameras[0].TranscodeHardware.Should().BeNull();
    }

    [Fact]
    public async Task An_undeployed_plane_lists_no_cameras_and_is_never_dialled()
    {
        var plane = new PlaneApi();
        var options = new CameraMediaPlaneOptions { Enabled = false };

        var cameras = await Service(options: options, plane: plane).GetCamerasAsync(Actor, CancellationToken.None);

        plane.Requests.Should().BeEmpty();
        cameras.Cameras.Should().BeEmpty();
        cameras.OrphanPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task The_hardware_probe_reports_what_the_remux_answered()
    {
        var options = ADeployedPlane();
        var remux = new RemuxApi();
        remux.Probe.Add(("ffmpeg:hardware#video=h264#hardware=vaapi", "h264_vaapi"));
        remux.Probe.Add(("ffmpeg:hardware#video=h265#hardware=cuda", "ERROR"));

        var hardware = await Service(options: options, remux: remux)
            .GetHardwareAsync(Actor, false, CancellationToken.None);

        hardware.RemuxReachable.Should().BeTrue();
        hardware.ProbedAtUtc.Should().Be(Now);
        hardware.Entries.Should().HaveCount(2);
        hardware.Entries[0].Codec.Should().Be("h264");
        hardware.Entries[0].Available.Should().BeTrue();
        hardware.Entries[0].ReportedName.Should().Be("h264_vaapi");
        hardware.Entries[1].Available.Should().BeFalse();
    }

    [Fact]
    public async Task A_remux_that_does_not_answer_the_probe_is_unreachable()
    {
        var remux = new RemuxApi { Answers = false };

        var hardware = await Service(remux: remux).GetHardwareAsync(Actor, false, CancellationToken.None);

        hardware.RemuxReachable.Should().BeFalse();
        hardware.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_hardware_read_does_not_probe_the_remux_again()
    {
        var remux = new RemuxApi();
        remux.Probe.Add(("ffmpeg:hardware#video=h264#hardware=vaapi", "h264_vaapi"));
        var service = Service(remux: remux);

        var first = await service.GetHardwareAsync(Actor, false, CancellationToken.None);
        var second = await service.GetHardwareAsync(Actor, false, CancellationToken.None);

        remux.Requests.Should().ContainSingle(route => route.EndsWith(ProbeRoute, StringComparison.Ordinal));
        second.Entries.Should().BeEquivalentTo(first.Entries);
    }

    [Fact]
    public async Task An_operator_asking_for_a_refresh_probes_the_remux_again()
    {
        var remux = new RemuxApi();
        var service = Service(remux: remux);

        await service.GetHardwareAsync(Actor, false, CancellationToken.None);
        await service.GetHardwareAsync(Actor, true, CancellationToken.None);

        remux.Requests.Count(route => route.EndsWith(ProbeRoute, StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task The_status_read_and_the_hardware_read_share_one_probe()
    {
        var remux = new RemuxApi();
        var service = Service(remux: remux);

        var status = await service.GetStatusAsync(Actor, CancellationToken.None);
        await service.GetHardwareAsync(Actor, false, CancellationToken.None);

        status.RemuxReachable.Should().BeTrue("the status read answers reachability from the probe");
        remux.Requests.Should().ContainSingle(route => route.EndsWith(ProbeRoute, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_undeployed_remux_is_never_dialled_for_hardware()
    {
        var remux = new RemuxApi();
        var options = new CameraMediaPlaneOptions { Enabled = false, EncoderHardware = "vaapi" };

        var hardware = await Service(options: options, remux: remux)
            .GetHardwareAsync(Actor, false, CancellationToken.None);

        remux.Requests.Should().BeEmpty();
        hardware.RemuxReachable.Should().BeFalse();
        hardware.ConfiguredEncoderHardware.Should().Be("vaapi");
    }

    private static CameraMediaPlaneOptions AViewerStunPlane(params string[] urls)
    {
        var plane = ADeployedPlane();
        plane.ViewerStunUrls.AddRange(urls);
        return plane;
    }

    [Fact]
    public async Task Viewer_stats_require_the_view_permission_and_read_nothing_without_it()
    {
        var store = Substitute.For<IViewerNegotiationStore>();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization
            .EnsurePermissionAsync(Actor, PermissionCodes.CamerasMediaView, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var act = () => Service(authorization: authorization, negotiations: store)
            .GetViewerStatsAsync(Actor, "24h", CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        await store.DidNotReceiveWithAnyArgs().ReadStatsAsync(default!, default, default);
    }

    [Theory]
    [InlineData("24h", 24 * 60)]
    [InlineData("30d", 30 * 24 * 60)]
    public async Task Viewer_stats_read_the_window_they_were_asked_for(string window, int minutes)
    {
        var store = Substitute.For<IViewerNegotiationStore>();
        var expected = new MediaPlaneViewerStatsResponse(
            window, 0, 0, [], new MediaPlaneViewerFailureShare(0, 0, 0, 0, 0, null),
            new MediaPlaneViewerFailureShare(0, 0, 0, 0, 0, null));
        store.ReadStatsAsync(window, Now - TimeSpan.FromMinutes(minutes), Arg.Any<CancellationToken>()).Returns(expected);

        var stats = await Service(negotiations: store).GetViewerStatsAsync(Actor, window, CancellationToken.None);

        stats.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task Viewer_stats_refuse_a_window_nobody_defined()
    {
        var act = () => Service().GetViewerStatsAsync(Actor, "7d", CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_status_carries_the_viewer_ice_block_with_the_stores_verdict_while_viewer_stun_is_on(bool noAddress)
    {
        var store = Substitute.For<IViewerNegotiationStore>();
        store.PlaneHasNoOffLanAddressAsync(Now - TimeSpan.FromMinutes(15), Arg.Any<CancellationToken>()).Returns(noAddress);

        var status = await Service(options: AViewerStunPlane("stun:stun.example.org:3478"), negotiations: store)
            .GetStatusAsync(Actor, CancellationToken.None);

        status.ViewerIce.Should().Be(new MediaPlaneViewerIceStatus(noAddress));
    }

    [Theory]
    [InlineData(false, "stun:stun.example.org:3478")]
    [InlineData(true)]
    [InlineData(true, "", "turn:relay.example.org")]
    public async Task The_status_has_no_viewer_ice_block_and_asks_nothing_while_viewer_stun_is_off(
        bool planeConfigured, params string[] urls)
    {
        var store = Substitute.For<IViewerNegotiationStore>();
        var options = planeConfigured ? AViewerStunPlane(urls) : new CameraMediaPlaneOptions();
        if (!planeConfigured)
        {
            options.ViewerStunUrls.AddRange(urls);
        }

        var status = await Service(options: options, negotiations: store).GetStatusAsync(Actor, CancellationToken.None);

        status.ViewerIce.Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().PlaneHasNoOffLanAddressAsync(default, default);
    }
}
