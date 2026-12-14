using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;

public sealed class PooledWebRtcSourceTests
{
    private static readonly CameraWebRtcSessionOptions NoOptions = new();

    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    private static Task<PooledRig> RigAsync(PoolSessionOptions? options = null) =>
        PooledRig.StartAsync(options, hostSets: rig => [new CameraHostEndpoints(new HostEndpoints(rig.Bindings, rig.BackendLog), rig.Handles)]);

    private static Task<Started> StartedAsync(PooledRig rig, params (string Key, string Value)[] config) =>
        StartedWithAsync(rig, rig.NewProbe(), config);

    private static async Task<Started> StartedWithAsync(PooledRig rig, ProbeFile probe, params (string Key, string Value)[] config)
    {
        var given = config.ToDictionary(pair => pair.Key, pair => pair.Value);
        given.TryAdd("webrtc", "open");
        given["probe"] = probe.Path;
        var instance = rig.NewInstance([.. given.Select(pair => (pair.Key, pair.Value))]);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return new Started(instance, probe, instance.Binding!, instance.Plugin.TryGetCapability<ICameraWebRtcSource>()!);
    }

    private static string GatePath(ProbeFile probe) => Path.Combine(Path.GetDirectoryName(probe.Path)!, "camera.gate");

    private static Task<CameraWebRtcOpening> OpenAsync(Started started, string source, ICameraSignalSink sink, CancellationToken cancellationToken = default) =>
        started.Source.OpenWebRtcSessionAsync(source, NoOptions, sink, cancellationToken).AsTask();

    private static async Task<CameraWebRtcOpening> OpenedAsync(Started started, string source, ICameraSignalSink sink) =>
        await OpenAsync(started, source, sink).GuardedAsync($"the open of {source}");

    private static CameraSignal FullSignal() =>
        new(CameraSignalKind.Candidate, "sdp-x", "candidate-x", "mid-x", 7, "reason-x", CameraEndReason.IceFailed) { Via = CameraAnswerVia.Camera };

    private sealed record Started(PooledRig.RigInstance Instance, ProbeFile Probe, PooledBinding Binding, ICameraWebRtcSource Source);

    private sealed class HeldResource : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_proxy_exists_only_for_a_contract_the_pool_listed()
    {
        await using var rig = await RigAsync();
        var full = await StartedAsync(rig);
        var bare = rig.NewBareInstance();
        await bare.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the bare instance to start");

        full.Instance.Plugin.TryGetCapability<ICameraWebRtcSource>().Should().BeOfType<PooledWebRtcSource>().And.BeSameAs(full.Source);
        bare.Plugin.TryGetCapability<ICameraWebRtcSource>().Should().BeNull();
        rig.NewInstance().Plugin.TryGetCapability<ICameraWebRtcSource>().Should().BeNull();
    }

    [Fact]
    public async Task The_handle_is_open_before_the_open_call_is_sent()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var viewer = new RecordingSignalSink();

        var opening = await OpenedAsync(started, "inside", viewer);
        await viewer.WaitForAsync(1);

        opening.Session.Should().NotBeNull();
        viewer.Raised.Should().Equal(FullSignal());
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(1);
        rig.Calls.OptionsOf(CameraTargets.Open).Single().Deadline.Should().Be(PoolDeadlines.Call);
        rig.Calls.OptionsOf(CameraTargets.Open).Single().Owner.Should().Be(PoolOwners.Instance(started.Instance.InstanceId));
    }

    [Fact]
    public async Task An_opened_session_is_a_handle_the_open_call_names()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);

        var opening = await OpenedAsync(started, "plain", new RecordingSignalSink());

        var request = rig.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single();
        request.InstanceId.Should().Be(started.Instance.InstanceId);
        request.SourceId.Should().Be("plain");
        rig.Handles.IsInUse(started.Binding, request.SessionId).Should().BeFalse();
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(1);
        await opening.Session!.DisposeAsync().AsTask().GuardedAsync("the dispose");
    }

    [Fact]
    public async Task A_refused_open_closes_the_handle_and_raises_nothing()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var viewer = new RecordingSignalSink();

        var opening = await OpenedAsync(started, "refuse", viewer);

        opening.Should().Be(CameraWebRtcOpening.Refused(CameraEndReason.Busy, "device busy detail"));
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(0);
        viewer.Raised.Should().BeEmpty();
        started.Probe.Lines().Should().Contain("webrtc-raised:refuse");
    }

    [Fact]
    public async Task A_failed_open_closes_the_handle_and_is_thrown_on()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var viewer = new RecordingSignalSink();

        var open = () => OpenAsync(started, "raise-throw", viewer);

        var failure = (await open.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the open to fail")).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(0);
        viewer.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_open_closes_the_handle_and_is_thrown_on()
    {
        await using var rig = await RigAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var started = await StartedWithAsync(rig, probe, ("camera-gate", GatePath(probe)));
        using var cancel = new CancellationTokenSource();
        var viewer = new RecordingSignalSink();

        var open = OpenAsync(started, "gated", viewer, cancel.Token);
        await probe.WaitForLineAsync("webrtc-open:gated").GuardedAsync("the plugin to start the open");
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open).GuardedAsync("the open to end with the caller's token");
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(0);
        viewer.Raised.Should().BeEmpty();
        await File.WriteAllTextAsync(GatePath(probe), "released");
        await probe.WaitForLineAsync("webrtc-disposed:gated").GuardedAsync("the late session to be disposed");
    }

    [Fact]
    public async Task A_sent_open_that_failed_is_followed_by_a_close_of_its_session()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);

        var open = () => OpenAsync(started, "raise-throw", new RecordingSignalSink());
        await open.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the open to fail");
        await rig.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the close of the failed open");

        var sent = rig.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single();
        rig.Calls.RequestsTo<WebRtcSessionRef>(CameraTargets.Close).Should().Equal(new WebRtcSessionRef(started.Instance.InstanceId, sent.SessionId));
        rig.Calls.OptionsOf(CameraTargets.Close).Single().Deadline.Should().Be(PooledWebRtcSession.CloseBound);
    }

    [Fact]
    public async Task A_sent_open_that_timed_out_is_followed_by_a_close_of_its_session()
    {
        await using var rig = await RigAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var started = await StartedWithAsync(rig, probe, ("camera-gate", GatePath(probe)));
        var armed = rig.Time.CreatedCount(PoolDeadlines.Call);

        var open = OpenAsync(started, "gated", new RecordingSignalSink());
        await probe.WaitForLineAsync("webrtc-open:gated").GuardedAsync("the plugin to start the open");
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Call, armed + 1).GuardedAsync("the open deadline to be armed");
        rig.Time.Advance(PoolDeadlines.Call);

        await Assert.ThrowsAsync<TimeoutException>(() => open).GuardedAsync("the open to end at its deadline");
        await rig.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the close of the timed out open");
        var sent = rig.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single();
        rig.Calls.RequestsTo<WebRtcSessionRef>(CameraTargets.Close).Should().Equal(new WebRtcSessionRef(started.Instance.InstanceId, sent.SessionId));
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(0);
        await File.WriteAllTextAsync(GatePath(probe), "released");
        await probe.WaitForLineAsync("webrtc-disposed:gated").GuardedAsync("the late session to be disposed");
    }

    [Fact]
    public async Task A_sent_open_that_was_cancelled_is_followed_by_a_close_of_its_session()
    {
        await using var rig = await RigAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var started = await StartedWithAsync(rig, probe, ("camera-gate", GatePath(probe)));
        using var cancel = new CancellationTokenSource();

        var open = OpenAsync(started, "gated", new RecordingSignalSink(), cancel.Token);
        await probe.WaitForLineAsync("webrtc-open:gated").GuardedAsync("the plugin to start the open");
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open).GuardedAsync("the open to end with the caller's token");
        await rig.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the close of the cancelled open");
        var sent = rig.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single();
        rig.Calls.RequestsTo<WebRtcSessionRef>(CameraTargets.Close).Should().Equal(new WebRtcSessionRef(started.Instance.InstanceId, sent.SessionId));
        await File.WriteAllTextAsync(GatePath(probe), "released");
        await probe.WaitForLineAsync("webrtc-disposed:gated").GuardedAsync("the late session to be disposed");
    }

    [Fact]
    public async Task An_open_on_a_binding_that_ended_is_pool_not_running_and_no_pool_call_exception_leaves_the_proxy()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var binding = started.Binding;
        rig.Bindings.Unbind(binding);

        var open = () => OpenAsync(started, "plain", new RecordingSignalSink());

        var failure = (await open.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the open to be refused")).Which;
        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Be(PooledCallFailures.NotConnected(PoolIds.Default));
        rig.Calls.CountOf(CameraTargets.Open).Should().Be(0);
    }

    [Fact]
    public async Task A_source_of_a_plugin_in_a_pool_that_connects_from_outside_names_that_pool()
    {
        await using var rig = await RigAsync();
        await rig.AddPoolAsync("second");
        rig.Assignments.Assign(PooledRig.FixtureTypeId, "second");
        var started = await StartedAsync(rig);
        rig.Bindings.Unbind(started.Instance.Plugin.Binding!);

        var open = () => OpenAsync(started, "plain", new RecordingSignalSink());

        var failure = (await open.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the open to be refused")).Which;
        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Be("The pool 'second' that runs this plugin is not connected.");
        rig.Calls.CountOf(CameraTargets.Open).Should().Be(0);
    }

    [Fact]
    public async Task An_open_on_a_binding_unbound_meanwhile_is_pool_not_running_without_a_call()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        rig.Handles.Unbound(started.Binding);

        var open = () => OpenAsync(started, "plain", new RecordingSignalSink());

        var failure = (await open.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the open to be refused")).Which;
        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Calls.CountOf(CameraTargets.Open).Should().Be(0);
    }

    [Fact]
    public async Task The_forty_ninth_session_of_an_instance_is_refused_out_of_resources_without_a_call()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        for (var number = 0; number < PooledWebRtcSource.MaxSessionsPerInstance; number++)
        {
            (await OpenedAsync(started, "plain", new RecordingSignalSink())).Session.Should().NotBeNull();
        }

        var refused = await OpenedAsync(started, "plain", new RecordingSignalSink());

        refused.Should().Be(CameraWebRtcOpening.Refused(CameraEndReason.OutOfResources, "The camera plugin holds its limit of WebRTC sessions"));
        rig.Calls.CountOf(CameraTargets.Open).Should().Be(PooledWebRtcSource.MaxSessionsPerInstance);
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(PooledWebRtcSource.MaxSessionsPerInstance);
    }

    [Fact]
    public async Task An_instance_at_its_handle_limit_is_refused_out_of_resources()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        for (var number = 0; number < PooledHandleLimits.MaxPerInstance; number++)
        {
            rig.Handles.Open(started.Binding, new HeldResource(), closeWhenIdle: false);
        }

        var refused = await OpenedAsync(started, "plain", new RecordingSignalSink());

        refused.Session.Should().BeNull();
        refused.Reason.Should().Be(CameraEndReason.OutOfResources);
        rig.Calls.CountOf(CameraTargets.Open).Should().Be(0);
    }

    [Fact]
    public async Task An_opening_is_rebuilt_member_by_member()
    {
        await using var rig = await RigAsync();
        var refused = await StartedAsync(rig);
        var unsupported = await StartedAsync(rig, ("webrtc", "none"));

        var busy = await OpenedAsync(refused, "refuse", new RecordingSignalSink());
        var notSupported = await OpenedAsync(unsupported, "plain", new RecordingSignalSink());

        busy.Session.Should().BeNull();
        busy.Reason.Should().Be(CameraEndReason.Busy);
        busy.Detail.Should().Be("device busy detail");
        notSupported.Should().Be(CameraWebRtcOpening.NotSupported);
        rig.Handles.Count<PooledSignalSink>(refused.Binding).Should().Be(0);
        rig.Handles.Count<PooledSignalSink>(unsupported.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Can_negotiate_asks_the_pool()
    {
        await using var rig = await RigAsync();
        var yes = await StartedAsync(rig, ("webrtc-can", "true"));
        var no = await StartedAsync(rig, ("webrtc-can", "false"));

        var answers = new[]
        {
            await yes.Source.CanNegotiateAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the yes answer"),
            await no.Source.CanNegotiateAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the no answer"),
        };

        answers.Should().Equal(true, false);
        rig.Calls.RequestsTo<CameraSourceRequest>(CameraTargets.CanNegotiate)
            .Should().BeEquivalentTo([new CameraSourceRequest(yes.Instance.InstanceId, "cam-1"), new CameraSourceRequest(no.Instance.InstanceId, "cam-1")]);
        rig.Calls.OptionsOf(CameraTargets.CanNegotiate).Select(options => options.Deadline).Should().OnlyContain(deadline => deadline == PooledCameraReads.Bound);
    }

    [Fact]
    public async Task A_send_reaches_the_pool_with_every_member()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var session = (await OpenedAsync(started, "plain", new RecordingSignalSink())).Session!;

        await session.SendAsync(new CameraSignal(CameraSignalKind.End, "sdp", "cand", "mid", 3, "reason", CameraEndReason.Busy) { Via = CameraAnswerVia.MediaPlane }).AsTask().GuardedAsync("the send");

        started.Probe.Lines().Should().Contain("webrtc-signal:plain:End|sdp|cand|mid|3|reason|Busy|media-plane");
        var sent = rig.Calls.RequestsTo<WebRtcSendRequest>(CameraTargets.Send).Single();
        sent.InstanceId.Should().Be(started.Instance.InstanceId);
        sent.SessionId.Should().Be(rig.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId);
        rig.Calls.OptionsOf(CameraTargets.Send).Single().Deadline.Should().Be(PoolDeadlines.Call);
        await session.DisposeAsync().AsTask().GuardedAsync("the dispose");
    }

    [Fact]
    public async Task Sends_reach_the_pool_in_the_order_the_relay_made_them()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var session = (await OpenedAsync(started, "plain", new RecordingSignalSink())).Session!;

        for (var number = 0; number < 5; number++)
        {
            await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: $"c{number}")).AsTask().GuardedAsync("a send");
        }

        rig.Calls.RequestsTo<WebRtcSendRequest>(CameraTargets.Send).Select(request => request.Signal.Candidate).Should().Equal("c0", "c1", "c2", "c3", "c4");
        await session.DisposeAsync().AsTask().GuardedAsync("the dispose");
    }

    [Fact]
    public async Task A_signal_the_plugin_raises_after_a_send_reaches_the_viewer_in_order()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var viewer = new RecordingSignalSink();
        var session = (await OpenedAsync(started, "plain", viewer)).Session!;

        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, "offer-sdp")).AsTask().GuardedAsync("the offer");
        await viewer.WaitForAsync(1);

        viewer.Raised.Should().Equal(new CameraSignal(CameraSignalKind.Answer, "fixture-answer"));
        await session.DisposeAsync().AsTask().GuardedAsync("the dispose");
    }

    [Fact]
    public async Task Dispose_closes_in_the_pool_within_its_bound_then_closes_the_handle()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var session = (await OpenedAsync(started, "plain", new RecordingSignalSink())).Session!;
        var handlesWhenAnswered = -1;
        rig.Calls.OnAnswered(CameraTargets.Close, () => handlesWhenAnswered = rig.Handles.Count<PooledSignalSink>(started.Binding));

        await session.DisposeAsync().AsTask().GuardedAsync("the dispose");

        handlesWhenAnswered.Should().Be(1);
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(0);
        rig.Calls.OptionsOf(CameraTargets.Close).Single().Deadline.Should().Be(PooledWebRtcSession.CloseBound);
        rig.Calls.RequestsTo<WebRtcSessionRef>(CameraTargets.Close).Single().InstanceId.Should().Be(started.Instance.InstanceId);
        started.Probe.Lines().Should().Contain("webrtc-disposed:plain");
    }

    [Fact]
    public async Task Dispose_twice_closes_once()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var session = (await OpenedAsync(started, "plain", new RecordingSignalSink())).Session!;

        await session.DisposeAsync().AsTask().GuardedAsync("the first dispose");
        await session.DisposeAsync().AsTask().GuardedAsync("the second dispose");

        rig.Calls.CountOf(CameraTargets.Close).Should().Be(1);
    }

    [Fact]
    public async Task A_dispose_whose_pool_call_fails_does_not_throw_and_closes_the_handle()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var session = (await OpenedAsync(started, "plain", new RecordingSignalSink())).Session!;
        await rig.Pair.A.CallAsync(LifecycleTargets.Dispose, new InstanceRef(started.Instance.InstanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty).GuardedAsync("the pool to drop the instance");

        var dispose = async () => await session.DisposeAsync();

        await dispose.Should().NotThrowAsync().GuardedAsync("the dispose to return");
        rig.Calls.CountOf(CameraTargets.Close).Should().Be(1);
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Unbinding_the_instance_raises_end_into_every_open_session_s_sink()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var first = new RecordingSignalSink();
        var second = new RecordingSignalSink();
        await OpenedAsync(started, "plain", first);
        await OpenedAsync(started, "plain", second);

        await rig.LoseReplica().GuardedAsync("the replica to be lost");
        rig.Bindings.UnbindReplica(rig.ReplicaId);
        await first.WaitForAsync(1);
        await second.WaitForAsync(1);

        first.Raised.Should().Equal(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Unknown));
        second.Raised.Should().Equal(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Unknown));
    }

    [Fact]
    public async Task A_binding_that_ends_while_the_open_is_in_flight_fails_the_open_and_signals_nobody()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var viewer = new RecordingSignalSink();
        var hold = rig.Calls.HoldCalls(CameraTargets.Open);

        var open = OpenAsync(started, "plain", viewer);
        await rig.Calls.WaitForCallAsync(CameraTargets.Open).GuardedAsync("the open call to be sent");
        rig.Bindings.Unbind(started.Binding);
        hold.Release();

        var failure = (await Assert.ThrowsAsync<PooledPluginCallException>(() => open).GuardedAsync("the open to fail"));
        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        viewer.Raised.Should().BeEmpty();
        rig.Handles.Count<PooledSignalSink>(started.Binding).Should().Be(0);
        await started.Probe.WaitForLineAsync("webrtc-disposed:plain").GuardedAsync("the kept session to be closed in the pool");
    }

    [Fact]
    public async Task The_ended_callback_returns_while_the_inner_sink_is_parked()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var viewer = new RecordingSignalSink { Park = new TaskCompletionSource() };
        await OpenedAsync(started, "inside", viewer);
        await viewer.WaitForAsync(1);

        await Task.Run(() => rig.Bindings.Unbind(started.Binding)).GuardedAsync("the unbind to return while the viewer's sink is parked");
        viewer.Park.SetResult();
        await viewer.WaitForAsync(2);

        viewer.Raised.Select(signal => signal.Kind).Should().Equal(CameraSignalKind.Candidate, CameraSignalKind.End);
    }

    [Fact]
    public async Task After_the_loss_send_and_dispose_send_nothing_and_do_not_throw()
    {
        await using var rig = await RigAsync();
        var started = await StartedAsync(rig);
        var session = (await OpenedAsync(started, "plain", new RecordingSignalSink())).Session!;
        await rig.LoseReplica().GuardedAsync("the replica to be lost");
        rig.Bindings.UnbindReplica(rig.ReplicaId);

        var send = async () => await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, "offer-sdp"));
        var dispose = async () => await session.DisposeAsync();

        await send.Should().NotThrowAsync().GuardedAsync("the send to return");
        await dispose.Should().NotThrowAsync().GuardedAsync("the dispose to return");
        rig.Calls.CountOf(CameraTargets.Send).Should().Be(0);
        rig.Calls.CountOf(CameraTargets.Close).Should().Be(0);
    }
}
