using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RemoteWebRtcSessionTests
{
    private static readonly CameraSignal Inside =
        new(CameraSignalKind.Candidate, "sdp-x", "candidate-x", "mid-x", 7, "reason-x", CameraEndReason.IceFailed) { Via = CameraAnswerVia.Camera };

    private static CameraSignal End() => new(CameraSignalKind.End, EndReason: CameraEndReason.Unknown);

    private static Task<ICameraWebRtcSession> SessionOf(CameraWebRtcOpening opening) => Task.FromResult(opening.Session!);

    [Fact]
    public async Task A_remote_object_with_the_contract_exposes_a_source_that_is_not_the_pooled_one_and_one_without_the_contract_exposes_none()
    {
        await using var rig = await RemoteCameraRig.StartAsync();

        rig.Source.Should().NotBeNull().And.NotBeOfType<PooledWebRtcSource>();
        new RemotePluginRig(InstanceContracts.Input).Plugin.TryGetCapability<ICameraWebRtcSource>().Should().BeNull();
    }

    [Fact]
    public async Task An_open_at_the_forwarder_relays_the_signal_the_plugin_raises_to_the_viewer_and_a_viewer_signal_reaches_the_plugin()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();

        var opening = await rig.OpenAsync("inside", viewer);
        await viewer.WaitForAsync(1);
        await opening.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, "offer-sdp")).AsTask().GuardedAsync("the viewer signal");
        await viewer.WaitForAsync(2);

        viewer.Raised.Should().Equal(Inside, new CameraSignal(CameraSignalKind.Answer, "fixture-answer"));
        rig.Probe.Lines().Should().Contain(line => line.StartsWith("webrtc-signal:inside:Offer|offer-sdp"));
        rig.Forwarded.Should().Equal(CameraTargets.Open, CameraTargets.Send);
    }

    [Fact]
    public async Task The_session_id_the_forwarder_chose_is_the_one_the_plugin_instance_holds()
    {
        await using var rig = await RemoteCameraRig.StartAsync();

        await rig.OpenAsync("plain", new RecordingSignalSink());

        var sessionId = rig.Pool.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId;
        sessionId.Should().NotBe(Guid.Empty);
        rig.Pool.Handles.IsInUse(rig.Binding, sessionId).Should().BeFalse();
        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(1);
    }

    [Fact]
    public async Task A_refused_open_is_rebuilt_with_its_reason_and_detail_and_holds_nothing_at_either_end()
    {
        await using var rig = await RemoteCameraRig.StartAsync();

        var opening = await rig.OpenAsync("refuse", new RecordingSignalSink());

        opening.Session.Should().BeNull();
        (opening.Reason, opening.Detail).Should().Be((CameraEndReason.Busy, "device busy detail"));
        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Signals_reach_the_viewer_in_order_while_the_viewer_takes_the_first_one_slowly()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var hold = new TaskCompletionSource();
        var viewer = new RecordingSignalSink { Park = hold };
        var opening = await rig.OpenAsync("plain", viewer);
        var sessionId = rig.Pool.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId;

        foreach (var name in new[] { "a", "b", "c" })
        {
            await rig.Pool.FromPoolAsync(
                CameraHostTargets.Signal,
                new CameraSignalRequest(rig.Instance.InstanceId, sessionId, CameraWireMapping.ToWire(new CameraSignal(CameraSignalKind.Candidate, Candidate: name))),
                PoolPluginJson.Default.CameraSignalRequest);
        }

        await viewer.WaitForAsync(1);
        viewer.Raised.Should().ContainSingle();
        hold.SetResult();
        await viewer.WaitForAsync(3);

        viewer.Raised.Select(signal => signal.Candidate).Should().Equal("a", "b", "c");
        await opening.Session!.DisposeAsync().AsTask().GuardedAsync("the dispose");
    }

    [Fact]
    public async Task The_end_of_the_binding_at_the_host_gives_the_viewer_an_end_and_later_viewer_signals_are_dropped()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        var opening = await rig.OpenAsync("plain", viewer);

        rig.Pool.Bindings.Unbind(rig.Binding);
        await viewer.WaitForAsync(1);
        var sent = rig.Forwarded.Count;
        await opening.Session!.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "late")).AsTask().GuardedAsync("a send after the end");

        viewer.Raised.Should().Equal(End());
        rig.Forwarded.Count.Should().Be(sent);
    }

    [Fact]
    public async Task A_callback_the_forwarder_does_not_know_is_unknown_and_the_host_ends_its_session()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        var opening = await rig.OpenAsync("plain", viewer);
        opening.Session.Should().NotBeNull();
        var sessionId = rig.Pool.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId;
        rig.Callbacks.Release(sessionId);

        await rig.Pool.FromPoolAsync(
            CameraHostTargets.Signal,
            new CameraSignalRequest(rig.Instance.InstanceId, sessionId, CameraWireMapping.ToWire(new CameraSignal(CameraSignalKind.Candidate, Candidate: "x"))),
            PoolPluginJson.Default.CameraSignalRequest);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the host to close the session it cannot call back");
        await rig.HostSessions.StopAsync(CancellationToken.None).GuardedAsync("the close to finish");

        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(0);
        viewer.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sequence_gap_gives_the_viewer_an_end_and_asks_the_host_to_close_the_session()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        await rig.OpenAsync("plain", viewer);
        var sessionId = rig.Pool.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId;
        var skipped = PoolCallbackWire.WriteRequest(new PoolCallbackRequest(
            PoolBuild.Current, rig.ForwarderProcess.ProcessId, sessionId, 5,
            JsonSerializer.SerializeToElement(CameraWireMapping.ToWire(new CameraSignal(CameraSignalKind.Candidate, Candidate: "x")), PoolPluginJson.Default.SignalWire)));

        var answer = PoolCallbackWire.ReadAnswer(await rig.Callbacks.HandleAsync(skipped, CancellationToken.None));
        await viewer.WaitForAsync(1);
        await rig.WaitForForwardAnsweredAsync(CameraTargets.Close);

        answer.Status.Should().Be(PoolCallbackStatus.OutOfOrder);
        viewer.Raised.Should().Equal(End());
        rig.Forwarded.Should().EndWith(CameraTargets.Close);
        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task A_refresh_that_no_longer_names_the_host_process_for_the_pool_ends_the_viewer_and_the_best_effort_close_is_sent()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        var opening = await rig.OpenAsync("plain", viewer);

        rig.Callbacks.OnRefreshed(new RemoteRefresh(new HashSet<Guid>(), new Dictionary<string, Guid>()));
        await viewer.WaitForAsync(1);
        await rig.WaitForForwardAnsweredAsync(CameraTargets.Close);

        viewer.Raised.Should().Equal(End());
        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(0);
        await opening.Session!.DisposeAsync().AsTask().GuardedAsync("the dispose");
    }

    [Fact]
    public async Task A_refresh_that_still_names_the_host_process_for_the_pool_ends_nothing()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        await rig.OpenAsync("plain", viewer);

        rig.Callbacks.OnRefreshed(new RemoteRefresh(
            new HashSet<Guid> { rig.HostProcess.ProcessId }, new Dictionary<string, Guid> { [PoolForwardRig.PoolId] = rig.HostProcess.ProcessId }));

        viewer.Raised.Should().BeEmpty();
        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(1);
    }

    [Theory]
    [InlineData(PoolForwardCodes.Gone)]
    [InlineData(PoolForwardCodes.NotHost)]
    public async Task A_send_the_host_answers_gone_or_not_host_ends_the_viewer_and_does_not_throw(string code)
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        var opening = await rig.OpenAsync("plain", viewer);
        rig.ForwardOverride = (target, _, _) => Task.FromResult<ReplicaRelayOutcome?>(target == CameraTargets.Send
            ? new ReplicaRelayOutcome.Answered(PoolForwardWire.Of(code))
            : new ReplicaRelayOutcome.NotTaken());

        var send = async () => await opening.Session!.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "x"));

        await send.Should().NotThrowAsync();
        await viewer.WaitForAsync(1);
        viewer.Raised.Should().Equal(End());
    }

    [Fact]
    public async Task A_send_the_relay_reports_target_gone_for_ends_the_viewer()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        var opening = await rig.OpenAsync("plain", viewer);
        rig.ForwardOverride = (_, _, _) => Task.FromResult<ReplicaRelayOutcome?>(new ReplicaRelayOutcome.TargetGone());

        await opening.Session!.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "x")).AsTask().GuardedAsync("the send");
        await viewer.WaitForAsync(1);

        viewer.Raised.Should().Equal(End());
    }

    [Fact]
    public async Task A_send_that_ends_unconfirmed_is_thrown_to_the_caller_and_does_not_end_the_viewer()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var viewer = new RecordingSignalSink();
        var opening = await rig.OpenAsync("plain", viewer);
        rig.ForwardOverride = (_, _, _) => Task.FromResult<ReplicaRelayOutcome?>(new ReplicaRelayOutcome.NoAnswer());

        var send = async () => await opening.Session!.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "x"));

        await send.Should().ThrowAsync<TimeoutException>();
        viewer.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task An_open_that_ends_unconfirmed_is_followed_by_a_best_effort_close_for_its_session()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        rig.ForwardOverride = async (target, payload, cancellationToken) =>
        {
            if (target != CameraTargets.Open)
            {
                return null;
            }

            await rig.HostHandleAsync(payload, cancellationToken);
            return new ReplicaRelayOutcome.NoAnswer();
        };

        var open = async () => await rig.Source.OpenWebRtcSessionAsync("plain", new CameraWebRtcSessionOptions(), new RecordingSignalSink());

        await open.Should().ThrowAsync<TimeoutException>();
        await rig.WaitForForwardAnsweredAsync(CameraTargets.Close);
        rig.Forwarded.Should().Equal(CameraTargets.Open, CameraTargets.Close);
        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(0);
    }

    [Theory]
    [InlineData("not-host")]
    [InlineData("forward_not_taken")]
    [InlineData("gone")]
    public async Task An_open_the_host_did_not_run_is_not_followed_by_a_close(string outcome)
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        rig.ForwardOverride = (_, _, _) => Task.FromResult<ReplicaRelayOutcome?>(outcome switch
        {
            "not-host" => new ReplicaRelayOutcome.Answered(PoolForwardWire.Of(PoolForwardCodes.NotHost)),
            "gone" => new ReplicaRelayOutcome.TargetGone(),
            _ => new ReplicaRelayOutcome.NotTaken(),
        });

        var open = async () => await rig.Source.OpenWebRtcSessionAsync("plain", new CameraWebRtcSessionOptions(), new RecordingSignalSink());

        var failure = (await open.Should().ThrowAsync<PooledPluginCallException>()).Which;
        PoolForwardCodes.RanNothing(failure.Code).Should().BeTrue();
        rig.Forwarded.Should().Equal(CameraTargets.Open);
    }

    [Fact]
    public async Task A_disposed_session_closes_at_the_host_once_and_a_late_callback_for_it_is_unknown()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var opening = await rig.OpenAsync("plain", new RecordingSignalSink());
        var sessionId = rig.Pool.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId;

        await opening.Session!.DisposeAsync().AsTask().GuardedAsync("the dispose");
        await opening.Session.DisposeAsync().AsTask().GuardedAsync("the second dispose");

        rig.Forwarded.Should().Equal(CameraTargets.Open, CameraTargets.Close);
        rig.Pool.Handles.Count<PooledSignalSink>(rig.Binding).Should().Be(0);
        var late = PoolCallbackWire.WriteRequest(new PoolCallbackRequest(
            PoolBuild.Current, rig.ForwarderProcess.ProcessId, sessionId, 1,
            JsonSerializer.SerializeToElement(CameraWireMapping.ToWire(new CameraSignal(CameraSignalKind.Candidate, Candidate: "x")), PoolPluginJson.Default.SignalWire)));
        PoolCallbackWire.ReadAnswer(await rig.Callbacks.HandleAsync(late, CancellationToken.None)).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }

    [Fact]
    public async Task A_close_the_host_answers_gone_for_is_done_and_does_not_throw()
    {
        await using var rig = await RemoteCameraRig.StartAsync();
        var opening = await rig.OpenAsync("plain", new RecordingSignalSink());
        var sessionId = rig.Pool.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId;
        await rig.HostSessions.RunAsync(
            new PoolForwardRequest(
                PoolBuild.Current, PoolForwardRig.PoolId, rig.Pool.ReplicaId.Value, rig.Instance.InstanceId, RemoteCameraRig.Incarnation, CameraTargets.Close,
                JsonSerializer.SerializeToElement(new WebRtcSessionRef(rig.Instance.InstanceId, sessionId), PoolPluginJson.Default.WebRtcSessionRef), 30_000),
            CancellationToken.None).GuardedAsync("the close at the host");

        var dispose = async () => await opening.Session!.DisposeAsync();

        await dispose.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Can_negotiate_is_a_forward_of_the_pool_read_and_a_failure_is_the_forwarders_to_handle()
    {
        await using var rig = await RemoteCameraRig.StartAsync(("webrtc-can", "true"));

        (await rig.Source.CanNegotiateAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the answer")).Should().BeTrue();

        rig.Forwarded.Should().Equal(CameraTargets.CanNegotiate);
        rig.ForwardOverride = (_, _, _) => Task.FromResult<ReplicaRelayOutcome?>(new ReplicaRelayOutcome.NotTaken());
        var refused = async () => await rig.Source.CanNegotiateAsync("cam-1", CancellationToken.None);
        (await refused.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.NotTaken);
    }
}
