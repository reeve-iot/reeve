using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Cameras;

public sealed class PoolCameraSessionsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static TheoryData<string> Targets => new(CameraTargets.CanNegotiate, CameraTargets.Open, CameraTargets.Send, CameraTargets.Close);

    private static async Task<Guid> CreatedAsync(PoolRig rig, ProbeFile probe, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, probe, [("webrtc", "open"), .. config]));
        return instance;
    }

    private static Task<WebRtcOpenAnswer> OpenAsync(PoolRig rig, Guid instance, string source, Guid session, CancellationToken cancellationToken = default, string? viewerHome = null) =>
        rig.CallAsync(CameraTargets.Open, new WebRtcOpenRequest(instance, source, session, Guid.NewGuid(), viewerHome), PoolPluginJson.Default.WebRtcOpenRequest, PoolPluginJson.Default.WebRtcOpenAnswer, null, cancellationToken);

    private static Task<PoolEmpty> SendAsync(PoolRig rig, Guid instance, Guid session, SignalWire signal) =>
        rig.CallAsync(CameraTargets.Send, new WebRtcSendRequest(instance, session, signal), PoolPluginJson.Default.WebRtcSendRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task<PoolEmpty> CloseAsync(PoolRig rig, Guid instance, Guid session) =>
        rig.CallAsync(CameraTargets.Close, new WebRtcSessionRef(instance, session), PoolPluginJson.Default.WebRtcSessionRef, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task<CanNegotiateAnswer> CanNegotiateAsync(PoolRig rig, Guid instance) =>
        rig.CallAsync(CameraTargets.CanNegotiate, new CameraSourceRequest(instance, "cam-1"), PoolPluginJson.Default.CameraSourceRequest, PoolPluginJson.Default.CanNegotiateAnswer, null, CancellationToken.None);

    private static SignalWire Offer() =>
        new(CameraSignalKindWire.Offer, "offer-sdp", null, null, null, null, CameraEndReasonWire.Unknown, null);

    private static async Task<WebRtcOpenAnswer> OpenedAsync(PoolRig rig, Guid instance, string source, Guid session) =>
        await Guarded.For(OpenAsync(rig, instance, source, session), $"the open of {source}");

    [Fact]
    public async Task An_open_keeps_the_plugin_s_session_and_answers_opened()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();

        var answer = await OpenedAsync(rig, instance, "plain", session);
        await Guarded.For(SendAsync(rig, instance, session, Offer()), "the send");

        answer.Should().Be(new WebRtcOpenAnswer(true, CameraEndReasonWire.Unknown, null));
        probe.Lines().Should().Contain("webrtc-signal:plain:Offer|offer-sdp|||||Unknown|");
    }

    [Fact]
    public async Task A_refused_open_answers_the_plugin_s_reason_and_detail()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();

        var answer = await OpenedAsync(rig, instance, "refuse", session);
        var send = await Assert.ThrowsAsync<PoolCallException>(() => SendAsync(rig, instance, session, Offer())).WaitAsync(HangGuard);

        answer.Should().Be(new WebRtcOpenAnswer(false, CameraEndReasonWire.Busy, "device busy detail"));
        send.Code.Should().Be(PluginCallCodes.SessionUnknown);
    }

    [Fact]
    public async Task An_unsupported_source_answers_the_sdk_s_not_supported_opening()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance));

        var answer = await OpenedAsync(rig, instance, "plain", Guid.NewGuid());

        answer.Should().Be(new WebRtcOpenAnswer(false, CameraEndReasonWire.Unsupported, null));
    }

    [Fact]
    public async Task An_open_that_throws_fails_the_call_as_the_plugin_s_failure_and_keeps_no_session()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();

        var open = await Assert.ThrowsAsync<PoolCallException>(() => OpenAsync(rig, instance, "raise-throw", session)).WaitAsync(HangGuard);
        var send = await Assert.ThrowsAsync<PoolCallException>(() => SendAsync(rig, instance, session, Offer())).WaitAsync(HangGuard);

        open.Code.Should().Be(PluginCallCodes.PluginFailed);
        open.Message.Should().Contain("webrtc refused after raise");
        send.Code.Should().Be(PluginCallCodes.SessionUnknown);
    }

    [Fact]
    public async Task A_second_open_of_one_session_id_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();
        await OpenedAsync(rig, instance, "plain", session);

        var second = await Assert.ThrowsAsync<PoolCallException>(() => OpenAsync(rig, instance, "other", session)).WaitAsync(HangGuard);
        await Guarded.For(SendAsync(rig, instance, session, Offer()), "the send to the first session");

        second.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        probe.Lines().Should().NotContain("webrtc-open:other");
        probe.Lines().Should().Contain("webrtc-signal:plain:Offer|offer-sdp|||||Unknown|");
    }

    [Fact]
    public async Task An_open_whose_call_was_cancelled_disposes_the_session_when_the_plugin_s_open_returns()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "camera.gate");
        var instance = await CreatedAsync(rig, probe, ("camera-gate", gate));
        var session = Guid.NewGuid();
        using var cancel = new CancellationTokenSource();

        var open = OpenAsync(rig, instance, "gated", session, cancel.Token);
        await Guarded.For(probe.WaitForLineAsync("webrtc-open:gated"), "the plugin to start the open");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open).WaitAsync(HangGuard);
        await Guarded.For(probe.WaitForLineAsync("webrtc-saw-cancel"), "the plugin to see the cancellation");
        probe.Lines().Should().NotContain("webrtc-disposed:gated");
        await File.WriteAllTextAsync(gate, "released");
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:gated"), "the late session to be disposed");
        var send = await Assert.ThrowsAsync<PoolCallException>(() => SendAsync(rig, instance, session, Offer())).WaitAsync(HangGuard);

        send.Code.Should().Be(PluginCallCodes.SessionUnknown);
    }

    [Fact]
    public async Task The_session_table_exists_for_an_instance_without_any_granted_facade()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        var services = rig.Host.HostServicesOf(instance)!;
        var answer = await OpenedAsync(rig, instance, "plain", Guid.NewGuid());

        services.Facades.CameraSessions.Should().NotBeNull();
        services.TryGet<Reeve.PluginAbstractions.IDeviceReadAccess>().Should().BeNull();
        answer.Opened.Should().BeTrue();
    }

    [Fact]
    public async Task A_signal_raised_inside_the_open_reaches_the_backend_before_the_open_answers()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();

        await OpenedAsync(rig, instance, "inside", session);

        var signals = rig.Recorded<CameraSignalRequest>();
        signals.Should().ContainSingle().Which.SessionId.Should().Be(session);
        signals[0].InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task Signals_reach_the_backend_in_the_order_they_were_raised()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        await OpenedAsync(rig, instance, "burst", Guid.NewGuid());
        await rig.WaitForAsync<CameraSignalRequest>(20);

        rig.Recorded<CameraSignalRequest>().Select(request => request.Signal.Candidate)
            .Should().Equal(Enumerable.Range(0, 20).Select(index => $"c{index}"));
    }

    [Fact]
    public async Task A_signal_carries_every_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        await OpenedAsync(rig, instance, "inside", Guid.NewGuid());

        rig.Recorded<CameraSignalRequest>().Single().Signal.Should().Be(
            new SignalWire(CameraSignalKindWire.Candidate, "sdp-x", "candidate-x", "mid-x", 7, "reason-x", CameraEndReasonWire.IceFailed, "camera"));
    }

    [Fact]
    public async Task A_raise_the_backend_refuses_does_not_throw_into_the_plugin()
    {
        await using var rig = await PoolRig.StartAsync();
        rig.SignalRefusal = _ => "signal_refused";
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        var answer = await OpenedAsync(rig, instance, "inside", Guid.NewGuid());

        answer.Opened.Should().BeTrue();
        probe.Lines().Should().Contain("webrtc-raised:inside");
        probe.Lines().Should().NotContain(line => line.StartsWith("webrtc-raise-threw", StringComparison.Ordinal));
        rig.Recorded<CameraSignalRequest>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_raise_the_backend_refuses_is_logged_once_with_its_code_and_without_the_signal()
    {
        await using var rig = await PoolRig.StartAsync();
        rig.SignalRefusal = _ => "signal_refused";
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        await OpenedAsync(rig, instance, "inside", Guid.NewGuid());

        var signal = rig.Recorded<CameraSignalRequest>().Should().ContainSingle().Subject.Signal;
        await Guarded.For(rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("signal_refused", StringComparison.Ordinal)), "the plugin's warning");
        var entries = rig.PluginLogs();
        entries.Where(entry => entry.Level == LogLevel.Warning).Should().ContainSingle().Which.Message.Should().Contain("signal_refused");
        entries.Should().OnlyContain(entry => !entry.Message.Contains(signal.Sdp!, StringComparison.Ordinal) && !entry.Message.Contains(signal.Candidate!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_open_the_backend_dropped_while_it_ran_is_refused_session_unknown_and_its_session_disposed()
    {
        await using var rig = await PoolRig.StartAsync();
        rig.SignalRefusal = _ => HandleCodes.Unknown;
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();

        var open = await Assert.ThrowsAsync<PoolCallException>(() => OpenAsync(rig, instance, "inside", session)).WaitAsync(HangGuard);
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:inside"), "the dropped session to be disposed");
        var send = await Assert.ThrowsAsync<PoolCallException>(() => SendAsync(rig, instance, session, Offer())).WaitAsync(HangGuard);

        open.Code.Should().Be(PluginCallCodes.SessionUnknown);
        probe.Lines().Count(line => line == "webrtc-disposed:inside").Should().Be(1);
        send.Code.Should().Be(PluginCallCodes.SessionUnknown);
    }

    [Theory]
    [InlineData(PluginCallCodes.InstanceUnknown)]
    [InlineData(PoolCallCodes.SessionEnded)]
    public async Task A_viewer_binding_or_a_viewer_home_the_backend_lost_ends_the_session_in_the_pool(string refusal)
    {
        await using var rig = await PoolRig.StartAsync();
        rig.SignalRefusal = _ => refusal;
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        var open = await Assert.ThrowsAsync<PoolCallException>(() => OpenAsync(rig, instance, "inside", Guid.NewGuid(), viewerHome: "backend-b")).WaitAsync(HangGuard);
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:inside"), "the session of the lost viewer to be disposed");

        open.Code.Should().Be(PluginCallCodes.SessionUnknown);
    }

    [Fact]
    public async Task A_refusal_that_a_session_without_a_viewer_home_gets_as_instance_unknown_leaves_the_session_open()
    {
        await using var rig = await PoolRig.StartAsync();
        rig.SignalRefusal = _ => PluginCallCodes.InstanceUnknown;
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        var answer = await OpenedAsync(rig, instance, "inside", Guid.NewGuid());

        answer.Opened.Should().BeTrue();
        probe.Lines().Should().NotContain("webrtc-disposed:inside");
    }

    [Fact]
    public async Task After_the_backend_answered_that_it_holds_no_such_session_the_sink_sends_nothing_and_the_session_is_disposed()
    {
        await using var rig = await PoolRig.StartAsync();
        rig.SignalRefusal = _ => HandleCodes.Unknown;
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();
        await OpenedAsync(rig, instance, "raise-on-dispose", session);

        await Guarded.For(SendAsync(rig, instance, session, Offer()), "the send that makes the plugin raise");
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:raise-on-dispose"), "the session to be disposed");
        await Guarded.For(probe.WaitForLineAsync("webrtc-raised:dispose"), "the dispose raise to return");
        var send = await Assert.ThrowsAsync<PoolCallException>(() => SendAsync(rig, instance, session, Offer())).WaitAsync(HangGuard);

        rig.Recorded<CameraSignalRequest>().Should().ContainSingle().Which.Signal.Sdp.Should().Be("fixture-answer");
        send.Code.Should().Be(PluginCallCodes.SessionUnknown);
    }

    [Fact]
    public async Task A_raise_after_the_close_sends_nothing()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();
        await OpenedAsync(rig, instance, "raise-on-dispose", session);

        await Guarded.For(CloseAsync(rig, instance, session), "the close");
        await Guarded.For(probe.WaitForLineAsync("webrtc-raised:dispose"), "the dispose raise to return");

        rig.Recorded<CameraSignalRequest>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_reaches_the_session_member_by_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();
        await OpenedAsync(rig, instance, "plain", session);

        await Guarded.For(SendAsync(rig, instance, session, new SignalWire(CameraSignalKindWire.End, "sdp", "cand", "mid", 3, "reason", CameraEndReasonWire.Busy, "media-plane")), "the send");

        probe.Lines().Should().Contain("webrtc-signal:plain:End|sdp|cand|mid|3|reason|Busy|media-plane");
    }

    [Fact]
    public async Task A_send_to_an_unknown_session_answers_session_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, rig.NewProbe());

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => SendAsync(rig, instance, Guid.NewGuid(), Offer())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.SessionUnknown);
    }

    [Fact]
    public async Task A_close_disposes_the_session_once_and_a_second_close_answers_success()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var session = Guid.NewGuid();
        await OpenedAsync(rig, instance, "plain", session);

        await Guarded.For(CloseAsync(rig, instance, session), "the first close");
        await Guarded.For(CloseAsync(rig, instance, session), "the second close");

        probe.Lines().Count(line => line == "webrtc-disposed:plain").Should().Be(1);
    }

    [Fact]
    public async Task Disposing_the_instance_disposes_the_sessions_it_still_holds_and_sends_no_signal_of_theirs()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        await OpenedAsync(rig, instance, "raise-on-dispose", Guid.NewGuid());
        await OpenedAsync(rig, instance, "plain", Guid.NewGuid());

        await Guarded.For(rig.DisposeInstanceAsync(instance), "the instance to be disposed");
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:raise-on-dispose"), "the first session to be disposed");
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:plain"), "the second session to be disposed");
        await Guarded.For(probe.WaitForLineAsync("webrtc-raised:dispose"), "the dispose raise to return");

        rig.Recorded<CameraSignalRequest>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_session_whose_dispose_throws_does_not_keep_the_others_open()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        await OpenedAsync(rig, instance, "dispose-throws-a", Guid.NewGuid());
        await OpenedAsync(rig, instance, "dispose-throws-b", Guid.NewGuid());
        await OpenedAsync(rig, instance, "plain", Guid.NewGuid());

        await Guarded.For(rig.DisposeInstanceAsync(instance), "the instance to be disposed");

        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:dispose-throws-a"), "the first throwing session");
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:dispose-throws-b"), "the second throwing session");
        await Guarded.For(probe.WaitForLineAsync("webrtc-disposed:plain"), "the plain session");
    }

    [Fact]
    public async Task Can_negotiate_answers_the_plugin_s_value()
    {
        await using var rig = await PoolRig.StartAsync();
        var yes = await CreatedAsync(rig, rig.NewProbe(), ("webrtc-can", "true"));
        var no = await CreatedAsync(rig, rig.NewProbe(), ("webrtc-can", "false"));
        var silent = await CreatedAsync(rig, rig.NewProbe());

        var answers = new[]
        {
            await Guarded.For(CanNegotiateAsync(rig, yes), "the yes answer"),
            await Guarded.For(CanNegotiateAsync(rig, no), "the no answer"),
            await Guarded.For(CanNegotiateAsync(rig, silent), "the silent answer"),
        };

        answers.Select(answer => answer.Value).Should().Equal(true, false, false);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_of_a_contract_the_instance_lacks_answers_capability_missing(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var bare = Guid.NewGuid();
        await rig.CreateAsync(rig.BareCreateRequest(bare));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, bare)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_naming_an_instance_the_pool_does_not_have_answers_instance_unknown(string target)
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, Guid.NewGuid())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    private static Task CallOf(PoolRig rig, string target, Guid instance) => target switch
    {
        CameraTargets.CanNegotiate => CanNegotiateAsync(rig, instance),
        CameraTargets.Open => OpenAsync(rig, instance, "plain", Guid.NewGuid()),
        CameraTargets.Send => SendAsync(rig, instance, Guid.NewGuid(), Offer()),
        _ => CloseAsync(rig, instance, Guid.NewGuid()),
    };
}
