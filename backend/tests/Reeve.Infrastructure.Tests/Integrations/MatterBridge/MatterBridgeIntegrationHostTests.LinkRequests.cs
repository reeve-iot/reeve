using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed partial class MatterBridgeIntegrationHostTests
{
    [Fact]
    public async Task A_media_ticket_request_for_a_camera_answers_a_ticket_that_expires_after_the_configured_lifetime()
    {
        var deviceId = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Guid.NewGuid(), "cam-1", DeviceType.Camera));
        var tickets = Substitute.For<IMatterBridgeMediaTicketService>();
        tickets.Issue(Arg.Any<MatterBridgeMediaTicket>(), Arg.Any<TimeSpan>()).Returns("ticket-1");
        var lifetime = TimeSpan.FromSeconds(new MatterBridgeOptions().MediaTicketLifetimeSeconds);

        var response = await MediaTicketThroughLink(deviceId.ToString(), access, tickets);

        response.Success.Should().BeTrue();
        response.Ticket.Should().Be("ticket-1");
        response.StreamPath.Should().Be(MatterBridgeWellKnownIds.MediaStreamPath);
        response.ExpiresAtUtc.Should().Be(DateTimeOffset.UnixEpoch.Add(lifetime).ToString("O"));
        tickets.Received(1).Issue(
            new MatterBridgeMediaTicket(deviceId, BridgeIdentityId, MatterBridgeWellKnownIds.MatterBridge), lifetime);
    }

    [Fact]
    public async Task A_media_ticket_request_for_a_device_without_camera_media_answers_NoStream()
    {
        var deviceId = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>()).Returns((CameraMediaRoute?)null);
        var tickets = Substitute.For<IMatterBridgeMediaTicketService>();

        var response = await MediaTicketThroughLink(deviceId.ToString(), access, tickets);

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("NoStream");
        tickets.DidNotReceiveWithAnyArgs().Issue(default!, default);
    }

    [Fact]
    public async Task A_media_ticket_request_whose_access_check_throws_answers_NotVisible()
    {
        var deviceId = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new UnauthorizedAccessException("denied"));

        var response = await MediaTicketThroughLink(deviceId.ToString(), access, Substitute.For<IMatterBridgeMediaTicketService>());

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("NotVisible");
    }

    [Fact]
    public async Task A_media_ticket_request_for_an_unparseable_device_id_answers_NotVisible()
    {
        var access = Substitute.For<ICameraMediaAccess>();

        var response = await MediaTicketThroughLink("not-a-guid", access, Substitute.For<IMatterBridgeMediaTicketService>());

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("NotVisible");
        await access.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default);
    }

    [Fact]
    public async Task A_camera_that_answers_an_error_status_makes_the_snapshot_Unreachable()
    {
        var response = await SnapshotFromCameraAnswering(new StubStatusHandler(HttpStatusCode.ServiceUnavailable, []));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("Unreachable");
        response.ErrorMessage.Should().Contain("503");
    }

    [Fact]
    public async Task A_camera_that_returns_an_empty_frame_makes_the_snapshot_Unreachable()
    {
        var response = await SnapshotFromCameraAnswering(new StubStatusHandler(HttpStatusCode.OK, []));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("Unreachable");
        response.DataBase64.Should().BeNull();
    }

    [Fact]
    public async Task A_frame_larger_than_two_megabytes_is_refused_as_TooLarge()
    {
        var response = await SnapshotFromCameraAnswering(new StubStatusHandler(HttpStatusCode.OK, new byte[(2 * 1024 * 1024) + 1]));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("TooLarge");
    }

    [Fact]
    public async Task A_frame_of_exactly_two_megabytes_is_returned()
    {
        var response = await SnapshotFromCameraAnswering(new StubStatusHandler(HttpStatusCode.OK, new byte[2 * 1024 * 1024]));

        response.Success.Should().BeTrue();
        Convert.FromBase64String(response.DataBase64!).Should().HaveCount(2 * 1024 * 1024);
    }

    [Fact]
    public async Task A_snapshot_whose_route_lookup_throws_answers_Unreachable_with_the_reason()
    {
        var deviceId = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("route lookup failed"));

        var response = await CaptureThroughLink(deviceId, access, Substitute.For<ICameraMediaOriginResolver>(), new StubJpegHandler([]));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("Unreachable");
        response.ErrorMessage.Should().Be("route lookup failed");
    }

    [Fact]
    public async Task The_oldest_command_leaves_the_replay_cache_once_it_holds_4096_and_runs_again()
    {
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => MatterBridgeFacadeRecords.Accepted(call.ArgAt<Guid>(1)));
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false);
        var responses = new List<MatterBridgeCommandResponse>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add(r);
        });
        var first = Guid.NewGuid();
        var newest = Guid.NewGuid();

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.CanonicalCommand, LightOn("corr-first", first));
        for (var i = 0; i < 4095; i++)
        {
            await link.IngestDataForTestAsync(MatterBridgeDataKinds.CanonicalCommand, LightOn($"corr-{i}", Guid.NewGuid()));
        }
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.CanonicalCommand, LightOn("corr-newest", newest));
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.CanonicalCommand, LightOn("corr-newest", newest));
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.CanonicalCommand, LightOn("corr-first", first));

        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, newest, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
        await control.Received(2).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, first, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
        responses.Should().HaveCount(4099);
    }

    [Fact]
    public async Task A_scene_activation_without_the_scenes_control_grant_answers_Rejected_and_runs_nothing()
    {
        var sceneId = Guid.NewGuid();
        var sceneService = Substitute.For<Reeve.Application.Scenes.ISceneService>();
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, [new SceneSummary(sceneId, "Movie Night")]);
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), scenes, false,
            cameraScopeFactory: SceneScopeFactory(sceneService),
            liveStateReader: new EmptyLiveStateReader { ExposedScenes = { sceneId } },
            sceneGrant: false);
        var responses = new List<MatterBridgeCommandResponse>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add(r);
        });

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.SceneActivate,
            new MatterBridgeSceneActivate("corr-ungranted", sceneId.ToString(), FabricIndex: 3));

        await sceneService.DidNotReceiveWithAnyArgs().ActivateSceneAsync(default, default, default);
        responses.Should().ContainSingle().Which.Should().Match<MatterBridgeCommandResponse>(
            r => !r.Success && r.ErrorCode == "Rejected" && r.ErrorMessage!.Contains("scenes.control"));
    }

    [Fact]
    public async Task A_fabric_event_is_logged_with_its_change_index_and_vendor()
    {
        var logger = new LinkLogRecorder();
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, logger: logger);

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.FabricEvent,
            new MatterBridgeFabricEvent("added", new MatterBridgeFabricDescriptor(4, 0x1234, "4", null), "2026-01-01T00:00:00Z"));

        logger.At(LogLevel.Information).Should().ContainSingle()
            .Which.Should().Be("Matter bridge fabric added: index 4, vendor 0x1234.");
    }

    [Fact]
    public async Task A_frame_of_an_unknown_kind_is_dropped_with_a_debug_line()
    {
        var logger = new LinkLogRecorder();
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, logger: logger);
        var sent = new List<string>();
        link.SetPublishObserverForTest((kind, _) => sent.Add(kind));

        await link.IngestDataForTestAsync("matterBridge.unknownKind", new { Value = 1 });

        sent.Should().BeEmpty();
        logger.At(LogLevel.Debug).Should().ContainSingle()
            .Which.Should().Contain("unrouted DATA frame with dataKind matterBridge.unknownKind");
        logger.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_commissioning_frame_that_arrives_after_the_link_stopped_is_logged_as_not_processed_not_as_a_failure()
    {
        var logger = new LinkLogRecorder();
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, logger: logger);
        await link.DisposeAsync();

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.Commissioning,
            new MatterBridgeCommissioningState(false, true, 0xFFF1, 0x8001, QrCodePayload: "MT:LATE"));

        logger.At(LogLevel.Information).Should().ContainSingle()
            .Which.Should().Contain($"stopped before it processed an inbound {MatterBridgeDataKinds.Commissioning} DATA frame");
        logger.At(LogLevel.Warning).Should().BeEmpty();
    }

    private static async Task<MatterBridgeSnapshotResponse> SnapshotFromCameraAnswering(HttpMessageHandler handler)
    {
        var deviceId = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Guid.NewGuid(), "cam-1", DeviceType.Camera));
        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Arg.Any<Guid>(), "cam-1", Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://192.0.2.10:1984"), SnapshotPath: "/api/frame.jpeg", MseStreamPath: null));
        return await CaptureThroughLink(deviceId, access, origins, handler);
    }

    private static async Task<MatterBridgeMediaTicketResponse> MediaTicketThroughLink(
        string deviceId, ICameraMediaAccess access, IMatterBridgeMediaTicketService tickets)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ICameraMediaAccess)).Returns(access);
        provider.GetService(typeof(IMatterBridgeMediaTicketService)).Returns(tickets);
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(
            IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UnixEpoch)));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), exposeCoordinators: false, cameraScopeFactory: scopeFactory);
        var sent = new List<(string CommandKind, object? Payload)>();
        link.SetPublishObserverForTest((commandKind, payload) => sent.Add((commandKind, payload)));

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.MediaTicketRequest,
            new MatterBridgeMediaTicketRequest("corr-ticket", deviceId, 1));

        var send = sent.Should().ContainSingle(x => x.CommandKind == MatterBridgeCommandKinds.MediaTicketResponse).Subject;
        var response = send.Payload.Should().BeOfType<MatterBridgeMediaTicketResponse>().Subject;
        response.CorrelationId.Should().Be("corr-ticket");
        return response;
    }

    private sealed class StubStatusHandler(HttpStatusCode status, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
    }

    private sealed class LinkLogRecorder : ILogger<MatterBridgeIntegrationHost.RunningLink>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<string> At(LogLevel level)
        {
            lock (entries) { return entries.Where(entry => entry.Level == level).Select(entry => entry.Message).ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries) { entries.Add((logLevel, formatter(state, exception))); }
        }
    }
}
