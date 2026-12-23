using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class CameraTests(NativeBuild build) : BehaviourTests(build)
{
    private const string SignalLine = "host " + CameraHostTargets.Signal;

    private static readonly Guid SessionId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly SignalWire Offer = Signal(CameraSignalKindWire.Offer) with { Sdp = "v=0 Grüße" };

    [Theory]
    [InlineData("door", "camera.example")]
    [InlineData("garden", "\"origin\":null")]
    public async Task The_place_of_a_cameras_pictures_is_passed_on(string camera, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.CallAsync(
                CameraTargets.MediaOrigin,
                new CameraSourceRequest(Side.InstanceId, camera),
                PoolPluginJson.Default.CameraSourceRequest,
                PoolPluginJson.Default.MediaOriginAnswer);
        })).Should().Contain(line => line.StartsWith("answer") && line.Contains(expected));

    [Theory]
    [InlineData("locked", "p@ss")]
    [InlineData("open", "rtsp://camera.example/open")]
    [InlineData("negotiated", "HostNegotiated")]
    [InlineData("none", "\"ingest\":null")]
    [InlineData("broken", "The camera is broken.")]
    public async Task The_way_into_the_media_plane_is_passed_on(string camera, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await IngestAsync(plugin, camera);
        })).Should().Contain(line => line.Contains(expected));

    [Fact]
    public async Task An_ingest_without_its_address_fails_and_says_so()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync();

        await IngestAsync(plugin, "no address");

        plugin.Lines[^1].Should().StartWith("failure").And.Contain("without 'address'");
    }

    [Theory]
    [InlineData("door", "\"value\":true")]
    [InlineData("garden", "\"value\":false")]
    [InlineData("broken", "The camera is broken.")]
    public async Task Whether_a_camera_negotiates_is_passed_on(string camera, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await CanNegotiateAsync(plugin, camera);
        })).Should().Contain(line => line.Contains(expected));

    [Fact]
    public async Task A_camera_negotiates_when_the_plugin_does_not_answer_the_question()
    {
        await using var plugin = await StartNativeAsync(omittedOperations: ["camera.can_negotiate"]);
        await plugin.StartAsync();

        (await CanNegotiateAsync(plugin, "garden"))!.Value.Should().BeTrue();
    }

    [Theory]
    [InlineData("refuse:Unknown")]
    [InlineData("refuse:HungUp")]
    [InlineData("refuse:Busy")]
    [InlineData("refuse:OutOfResources")]
    [InlineData("refuse:IceFailed")]
    [InlineData("refuse:Timeout")]
    [InlineData("unsupported")]
    [InlineData("wordy")]
    [InlineData("broken")]
    public async Task A_session_that_was_not_opened_takes_no_signal(string camera) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, camera);
            await SendAsync(plugin, Offer);
        })).Should().Contain(line => line.Contains(PluginCallCodes.SessionUnknown));

    [Fact]
    public async Task Signals_go_both_ways_until_the_session_is_closed()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, "door");
            await SendAsync(plugin, Offer);
            await SendAsync(plugin, Signal(CameraSignalKindWire.Answer) with { Sdp = "v=0", Via = "media-plane" });
            await SendAsync(plugin, Signal(CameraSignalKindWire.Candidate) with { Candidate = "candidate:7", SdpMid = "1", SdpMLineIndex = 1 });
            await SendAsync(plugin, Signal(CameraSignalKindWire.End) with { Reason = "bye", EndReason = CameraEndReasonWire.IceFailed });
            await SignalFromThePluginAsync(plugin);
            await CloseAsync(plugin);
            await CloseAsync(plugin);
            await SignalFromThePluginAsync(plugin);
            await SendAsync(plugin, Offer);
        });

        lines.Count(line => line.StartsWith(SignalLine)).Should().Be(5);
        lines.Should().ContainSingle(line => line.Contains("on its own"));
        lines.Should().ContainSingle(line => IsClosing(line));
        lines[^1].Should().Contain(PluginCallCodes.SessionUnknown);
    }

    [Fact]
    public async Task Signals_before_the_session_is_open_arrive_in_order() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, "early");
        })).Where(line => line.StartsWith(SignalLine)).Should().SatisfyRespectively(
            first => first.Should().Contain("v=0 early"),
            second => second.Should().Contain("candidate:1"));

    [Fact]
    public async Task Signals_raised_without_waiting_keep_their_order() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, "door");
            await SendAsync(plugin, Signal(CameraSignalKindWire.Offer) with { Reason = "burst" });
        })).Count(line => line.StartsWith(SignalLine)).Should().Be(50);

    [Fact]
    public async Task A_signal_of_a_session_that_does_not_exist_is_ignored()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, "door");
            await SendAsync(plugin, Signal(CameraSignalKindWire.Offer) with { Reason = "stray" });
        });

        lines.Should().NotContain(line => line.StartsWith(SignalLine));
        lines[^1].Should().StartWith("answer");
    }

    [Fact]
    public Task A_signal_the_camera_cannot_take_fails() =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, "door");
            await SendAsync(plugin, Signal(CameraSignalKindWire.Offer) with { Reason = "broken" });
        });

    [Fact]
    public Task A_second_session_with_the_same_id_is_refused() =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, "door");
            await OpenAsync(plugin, "door");
            await SendAsync(plugin, Offer);
        });

    [Fact]
    public async Task A_signal_the_host_does_not_take_is_logged_and_the_session_goes_on() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await OpenAsync(plugin, "door");
            plugin.Host.Answer(CameraHostTargets.Signal, _ => throw new PoolCallException(HostFaultCodes.HostFailed, "The viewer is slow."));
            await SendAsync(plugin, Offer);
            plugin.Host.Answer(CameraHostTargets.Signal, _ => new { });
            await SendAsync(plugin, Offer);
        })).Count(line => line.StartsWith(SignalLine)).Should().Be(2);

    [Fact]
    public async Task A_session_the_host_has_lost_is_closed_once()
    {
        var lines = await SameAsync(
            async plugin =>
            {
                await plugin.StartAsync();
                await OpenAsync(plugin, "door");
                plugin.Host.Answer(CameraHostTargets.Signal, _ => throw new PoolCallException(HandleCodes.Unknown, "The viewer is gone."));
                await SendAsync(plugin, Offer);
                await plugin.WaitForAsync("\"closed\"");
                await SignalFromThePluginAsync(plugin);
                await CloseAsync(plugin);
            },
            inAnyOrder: true);

        lines.Should().ContainSingle(line => line.StartsWith(SignalLine)).And.ContainSingle(line => IsClosing(line));
    }

    [Fact]
    public async Task A_session_that_opens_after_the_viewer_gave_up_is_closed() =>
        (await SameAsync(async plugin =>
        {
            var goOn = new TaskCompletionSource();
            await plugin.StartAsync();
            plugin.Host.Answer(BaselineTargets.DeviceEvent, _ =>
            {
                goOn.Task.Wait();
                return new { };
            });
            using var giveUp = new CancellationTokenSource();
            var opening = OpenAsync(plugin, "slow", giveUp.Token);
            await plugin.WaitForAsync("\"opening\"");
            await giveUp.CancelAsync();
            await opening;
            goOn.SetResult();
            await plugin.WaitForAsync("\"closed\"");
            await SendAsync(plugin, Offer);
        })).Should().Contain($"cancelled {CameraTargets.Open}").And.NotContain(line => line.StartsWith(SignalLine));

    [Fact]
    public async Task An_instance_that_ends_with_an_open_session_ends_without_a_complaint()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync();
        await OpenAsync(plugin, "door");

        await plugin.StopAsync();
        await plugin.DisposeInstanceAsync();

        plugin.Lines[^1].Should().StartWith("answer");
        plugin.Lines.Should().NotContain(line => IsClosing(line) || line.StartsWith("log Warning"));
        plugin.Host.LibraryLog.Lines.Should().NotContain(line => line.StartsWith("log Warning"));
    }

    private static bool IsClosing(string line) => line.StartsWith("host ") && line.Contains("\"closed\"");

    private static SignalWire Signal(CameraSignalKindWire kind) => new(kind, null, null, null, null, null, CameraEndReasonWire.Unknown, null);

    private static Task IngestAsync(Side plugin, string camera) =>
        plugin.CallAsync(
            CameraTargets.PlaneIngest,
            new CameraSourceRequest(Side.InstanceId, camera),
            PoolPluginJson.Default.CameraSourceRequest,
            PoolPluginJson.Default.PlaneIngestAnswer);

    private static Task<CanNegotiateAnswer?> CanNegotiateAsync(Side plugin, string camera) =>
        plugin.CallAsync(
            CameraTargets.CanNegotiate,
            new CameraSourceRequest(Side.InstanceId, camera),
            PoolPluginJson.Default.CameraSourceRequest,
            PoolPluginJson.Default.CanNegotiateAnswer);

    private static Task OpenAsync(Side plugin, string camera, CancellationToken cancellationToken = default) =>
        plugin.CallAsync(
            CameraTargets.Open,
            new WebRtcOpenRequest(Side.InstanceId, camera, SessionId, Side.BindingId, null),
            PoolPluginJson.Default.WebRtcOpenRequest,
            PoolPluginJson.Default.WebRtcOpenAnswer,
            cancellationToken);

    private static Task SendAsync(Side plugin, SignalWire signal) =>
        plugin.CallAsync(
            CameraTargets.Send,
            new WebRtcSendRequest(Side.InstanceId, SessionId, signal),
            PoolPluginJson.Default.WebRtcSendRequest,
            PoolProtocolJson.Default.PoolEmpty);

    private static Task CloseAsync(Side plugin) =>
        plugin.CallAsync(
            CameraTargets.Close,
            new WebRtcSessionRef(Side.InstanceId, SessionId),
            PoolPluginJson.Default.WebRtcSessionRef,
            PoolProtocolJson.Default.PoolEmpty);

    private static Task SignalFromThePluginAsync(Side plugin) => PeerTests.PeerAsync(plugin, "signal");
}
