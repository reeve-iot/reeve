using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RemoteWebRtcHostSessionsTests
{
    private static readonly ReplicaProcess Forwarder = new("forwarder", Guid.NewGuid());

    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    private static CameraSignal Candidate(string name) => new(CameraSignalKind.Candidate, Candidate: name);

    private sealed class HostRig : IAsyncDisposable
    {
        private readonly ConcurrentQueue<PoolCallbackRequest> callbacks = new();
        private readonly ConcurrentQueue<Func<PoolCallbackRequest, Task<ReplicaRelayOutcome>>> scripted = new();
        private int inFlight;
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

        public required List<string> Warnings { get; init; }

        public required PooledRig Pool { get; init; }

        public required FakeTimeProvider Time { get; init; }

        public required PooledRig.RigInstance Instance { get; init; }

        public required ProbeFile Probe { get; init; }

        public required IReplicaRequestRelay Relay { get; init; }

        public required RemoteWebRtcHostSessions Sessions { get; init; }

        public required PooledBinding Binding { get; init; }

        public int MaxInFlight { get; private set; }

        public IReadOnlyList<PoolCallbackRequest> Callbacks => [.. callbacks];

        public static async Task<HostRig> StartAsync(PoolSessionOptions? options = null, params (string Key, string Value)[] config)
        {
            var pool = await PooledRig.StartAsync(options, hostSets: rig => [new CameraHostEndpoints(new HostEndpoints(rig.Bindings, rig.BackendLog), rig.Handles)]);
            var probe = pool.NewProbe();
            var given = config.ToDictionary(pair => pair.Key, pair => pair.Value);
            given.TryAdd("webrtc", "open");
            given["probe"] = probe.Path;
            var instance = pool.NewInstance([.. given.Select(pair => (pair.Key, pair.Value))]);
            await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
            var time = new FakeTimeProvider();
            var warnings = new List<string>();
            var relay = Substitute.For<IReplicaRequestRelay>();
            relay.Local.Returns(new ReplicaProcess("host", Guid.NewGuid()));
            relay.MaxPayloadBytes.Returns(1024 * 1024);
            var manager = Substitute.For<IPluginInstanceManager>();
            manager.GetPlugin(instance.InstanceId).Returns(instance.Plugin);
            var rig = new HostRig
            {
                Pool = pool,
                Time = time,
                Warnings = warnings,
                Instance = instance,
                Binding = instance.Binding!,
                Probe = probe,
                Relay = relay,
                Sessions = new RemoteWebRtcHostSessions(relay, new Lazy<IPluginInstanceManager>(manager), time, new CapturingLoggers(warnings)),
            };
            relay.SendWithoutRosterAsync(
                    Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(call => rig.RespondAsync(call.ArgAt<string>(2)));
            return rig;
        }

        public void ScriptNext(Func<PoolCallbackRequest, Task<ReplicaRelayOutcome>> answer) => scripted.Enqueue(answer);

        public void AnswerAll(string status) => AnswerAll(_ => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered(PoolCallbackWire.Of(status))));

        private Func<PoolCallbackRequest, Task<ReplicaRelayOutcome>> fallback = _ =>
            Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered(PoolCallbackWire.Of(PoolCallbackStatus.Ok)));

        public void AnswerAll(Func<PoolCallbackRequest, Task<ReplicaRelayOutcome>> answer) => fallback = answer;

        private async Task<ReplicaRelayOutcome> RespondAsync(string payload)
        {
            var request = PoolCallbackWire.ReadRequest(payload);
            MaxInFlight = Math.Max(MaxInFlight, Interlocked.Increment(ref inFlight));
            try
            {
                var answer = scripted.TryDequeue(out var next) ? next : fallback;
                var task = answer(request);
                Note(request);
                return await task;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        private void Note(PoolCallbackRequest request)
        {
            lock (waiting)
            {
                callbacks.Enqueue(request);
                foreach (var waiter in waiting.Where(waiter => callbacks.Count >= waiter.Count).ToList())
                {
                    waiting.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }
        }

        public Task WaitForCallbacksAsync(int count)
        {
            lock (waiting)
            {
                if (callbacks.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task.GuardedAsync($"{count} callbacks to be sent to the forwarder");
            }
        }

        public PoolForwardRequest Request(string target, JsonElement body) =>
            new(PoolBuild.Current, PoolForwardRig.PoolId, Pool.ReplicaId.Value, Instance.InstanceId, 1, target, body, 30_000);

        public async Task<WebRtcOpenAnswer> OpenAsync(Guid sessionId, string source = "plain", CancellationToken cancellationToken = default)
        {
            var body = JsonSerializer.SerializeToElement(
                new RemoteWebRtcOpenRequest(Forwarder, source, sessionId), PoolForwardJsonContext.Default.RemoteWebRtcOpenRequest);
            var answer = await Sessions.RunAsync(Request(CameraTargets.Open, body), cancellationToken).GuardedAsync($"the open of {source}");
            return answer.Deserialize(PoolPluginJson.Default.WebRtcOpenAnswer)!;
        }

        public Task<JsonElement> SendAsync(Guid sessionId, CameraSignal signal) =>
            Sessions.RunAsync(
                Request(CameraTargets.Send, JsonSerializer.SerializeToElement(
                    new WebRtcSendRequest(Instance.InstanceId, sessionId, CameraWireMapping.ToWire(signal)), PoolPluginJson.Default.WebRtcSendRequest)),
                CancellationToken.None);

        public Task<JsonElement> CloseAsync(Guid sessionId) =>
            Sessions.RunAsync(
                Request(CameraTargets.Close, JsonSerializer.SerializeToElement(
                    new WebRtcSessionRef(Instance.InstanceId, sessionId), PoolPluginJson.Default.WebRtcSessionRef)),
                CancellationToken.None);

        public Task PluginRaisesAsync(Guid sessionId, CameraSignal signal) =>
            Pool.FromPoolAsync(
                CameraHostTargets.Signal,
                new CameraSignalRequest(Instance.InstanceId, sessionId, CameraWireMapping.ToWire(signal)),
                PoolPluginJson.Default.CameraSignalRequest);

        public int Handles => Pool.Handles.Count<PooledSignalSink>(Binding);

        public async Task SettleAsync() => await Sessions.StopAsync(CancellationToken.None).GuardedAsync("the closes in flight to finish");

        public async ValueTask DisposeAsync() => await Pool.DisposeAsync();
    }

    private static PoolCallbackRequest[] Of(HostRig rig, Guid sessionId) => [.. rig.Callbacks.Where(callback => callback.SessionId == sessionId)];

    private static CameraSignal SignalOf(PoolCallbackRequest callback) =>
        CameraWireMapping.ToSdk(callback.Body.Deserialize(PoolPluginJson.Default.SignalWire)!);

    [Fact]
    public async Task An_open_runs_the_pooled_source_with_the_session_id_the_forwarder_chose_and_answers_opened()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();

        var answer = await rig.OpenAsync(sessionId);

        answer.Opened.Should().BeTrue();
        rig.Pool.Calls.RequestsTo<WebRtcOpenRequest>(CameraTargets.Open).Single().SessionId.Should().Be(sessionId);
        rig.Handles.Should().Be(1);
    }

    [Fact]
    public async Task A_signal_the_plugin_raises_while_it_opens_is_sent_to_the_forwarder_process_as_the_first_callback()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();

        await rig.OpenAsync(sessionId, "inside");
        await rig.WaitForCallbacksAsync(1);

        var callback = Of(rig, sessionId).Single();
        (callback.Build, callback.Sequence).Should().Be((PoolBuild.Current, 1L));
        SignalOf(callback).Should().Be(new CameraSignal(CameraSignalKind.Candidate, "sdp-x", "candidate-x", "mid-x", 7, "reason-x", CameraEndReason.IceFailed) { Via = CameraAnswerVia.Camera });
        await rig.Relay.Received(1).SendWithoutRosterAsync(
            Forwarder, PoolCallbackWire.Kind, Arg.Any<string>(), PoolCallbackBudget.CallbackAnswerBudget, PoolCallbackBudget.Take, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Callbacks_leave_one_at_a_time_in_the_order_of_the_signals_while_one_is_slow()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        var slow = new TaskCompletionSource<ReplicaRelayOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.ScriptNext(_ => slow.Task);
        await rig.OpenAsync(sessionId);

        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.PluginRaisesAsync(sessionId, Candidate("b"));
        await rig.PluginRaisesAsync(sessionId, Candidate("c"));
        await rig.WaitForCallbacksAsync(1);

        rig.Callbacks.Should().ContainSingle();
        slow.SetResult(new ReplicaRelayOutcome.Answered(PoolCallbackWire.Of(PoolCallbackStatus.Ok)));
        await rig.WaitForCallbacksAsync(3);

        var sent = Of(rig, sessionId);
        sent.Select(callback => callback.Sequence).Should().Equal(1L, 2L, 3L);
        sent.Select(callback => SignalOf(callback).Candidate).Should().Equal("a", "b", "c");
        rig.MaxInFlight.Should().Be(1);
    }

    public static TheoryData<string> RefusingAnswers => new()
    {
        PoolCallbackStatus.UnknownSession,
        PoolCallbackStatus.OutOfOrder,
        PoolCallbackStatus.Late,
        PoolCallbackStatus.Failed,
        PoolCallbackStatus.Fenced,
        PoolCallbackStatus.BuildMismatch,
        PoolCallbackStatus.Unreadable,
        "not-a-status",
    };

    [Theory]
    [MemberData(nameof(RefusingAnswers))]
    public async Task A_callback_the_forwarder_does_not_accept_ends_the_session_closes_its_handle_and_the_pool_session_and_sends_one_end_and_nothing_more(string status)
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        rig.AnswerAll(status);
        await rig.OpenAsync(sessionId);

        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.WaitForCallbacksAsync(1);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the pool session to be closed");
        await rig.SettleAsync();
        var later = () => rig.PluginRaisesAsync(sessionId, Candidate("b"));

        await later.Should().ThrowAsync<PoolCallException>();
        rig.Handles.Should().Be(0);
        rig.Callbacks.Select(callback => callback.Sequence).Should().Equal(1L, 2L);
        SignalOf(rig.Callbacks[1]).Kind.Should().Be(CameraSignalKind.End);
        lock (rig.Warnings)
        {
            rig.Warnings.Should().NotContain(text => text.Contains("could not be sent the end", StringComparison.Ordinal));
        }

        rig.Pool.Calls.RequestsTo<WebRtcSessionRef>(CameraTargets.Close).Single().SessionId.Should().Be(sessionId);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("not-taken")]
    [InlineData("no-answer")]
    [InlineData("failed")]
    [InlineData("throws")]
    public async Task A_callback_that_got_no_answer_from_the_forwarder_ends_the_session_the_same_way(string outcome)
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        rig.AnswerAll(_ => outcome switch
        {
            "gone" => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.TargetGone()),
            "not-taken" => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.NotTaken()),
            "no-answer" => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.NoAnswer()),
            "failed" => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Failed()),
            _ => Task.FromException<ReplicaRelayOutcome>(new InvalidOperationException("relay broke")),
        });
        await rig.OpenAsync(sessionId);

        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.WaitForCallbacksAsync(2);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the pool session to be closed");
        await rig.SettleAsync();

        rig.Handles.Should().Be(0);
        rig.Callbacks.Select(callback => callback.Sequence).Should().Equal(1L, 2L);
        SignalOf(rig.Callbacks[1]).Kind.Should().Be(CameraSignalKind.End);
        lock (rig.Warnings)
        {
            rig.Warnings.Count(text => text.Contains("could not be sent the end", StringComparison.Ordinal)).Should().Be(1);
        }
    }

    [Fact]
    public async Task The_close_in_the_pool_is_not_held_by_an_end_callback_the_forwarder_is_slow_to_answer()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        var slowEnd = new TaskCompletionSource<ReplicaRelayOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.ScriptNext(_ => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered(PoolCallbackWire.Of(PoolCallbackStatus.UnknownSession))));
        rig.ScriptNext(_ => slowEnd.Task);
        await rig.OpenAsync(sessionId);

        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.WaitForCallbacksAsync(2);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the pool session to be closed while the end is still unanswered");
        slowEnd.SetResult(new ReplicaRelayOutcome.Answered(PoolCallbackWire.Of(PoolCallbackStatus.Ok)));
        await rig.SettleAsync();

        rig.Handles.Should().Be(0);
    }

    [Fact]
    public async Task The_cap_of_sessions_is_not_consumed_by_remote_sessions_that_ended()
    {
        await using var rig = await HostRig.StartAsync();
        rig.AnswerAll(PoolCallbackStatus.UnknownSession);
        var ended = Enumerable.Range(0, PooledWebRtcSource.MaxSessionsPerInstance).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var sessionId in ended)
        {
            (await rig.OpenAsync(sessionId)).Opened.Should().BeTrue();
        }

        rig.Handles.Should().Be(PooledWebRtcSource.MaxSessionsPerInstance);
        foreach (var sessionId in ended)
        {
            await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        }

        await rig.WaitForCallbacksAsync(ended.Length);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close, ended.Length).GuardedAsync("every ended session to be closed");
        await rig.SettleAsync();

        rig.Handles.Should().Be(0);
        foreach (var _ in ended)
        {
            (await rig.OpenAsync(Guid.NewGuid())).Opened.Should().BeTrue();
        }

        rig.Handles.Should().Be(PooledWebRtcSource.MaxSessionsPerInstance);
    }

    [Fact]
    public async Task The_end_of_the_binding_is_sent_to_the_forwarder_as_an_end_signal_and_nothing_stays_held()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        await rig.OpenAsync(sessionId);

        rig.Pool.Bindings.Unbind(rig.Binding);
        await rig.WaitForCallbacksAsync(1);
        await rig.SettleAsync();

        var end = SignalOf(Of(rig, sessionId).Single());
        (end.Kind, end.EndReason).Should().Be((CameraSignalKind.End, CameraEndReason.Unknown));
        rig.Handles.Should().Be(0);
        await UntilUnknownAsync(rig, sessionId);
    }

    private static async Task UntilUnknownAsync(HostRig rig, Guid sessionId)
    {
        using var guard = new CancellationTokenSource(LeaseCluster.Guard);
        while (await rig.SendAsync(sessionId, Candidate("late")).Succeeded())
        {
            if (guard.IsCancellationRequested)
            {
                throw new TimeoutException($"Waited {LeaseCluster.Guard.TotalSeconds:0} s for the host to drop the session after the answer to its end.");
            }

            await Task.Yield();
        }
    }

    [Fact]
    public async Task An_end_signal_of_the_plugin_is_delivered_and_then_the_host_closes_the_session()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        await rig.OpenAsync(sessionId);

        await rig.PluginRaisesAsync(sessionId, new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.HungUp));
        await rig.WaitForCallbacksAsync(1);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the pool session to be closed");
        await rig.SettleAsync();

        SignalOf(Of(rig, sessionId).Single()).Should().Be(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.HungUp));
        rig.Handles.Should().Be(0);
    }

    [Fact]
    public async Task A_viewer_signal_reaches_the_plugin_and_one_for_a_session_the_host_does_not_hold_answers_gone()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        await rig.OpenAsync(sessionId);

        await rig.SendAsync(sessionId, Candidate("viewer-c")).GuardedAsync("the send");
        var unknown = () => rig.SendAsync(Guid.NewGuid(), Candidate("x"));

        rig.Probe.Lines().Should().Contain(line => line.StartsWith("webrtc-signal:plain:Candidate|"));
        var failure = (await unknown.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PoolForwardCodes.Gone);
    }

    [Fact]
    public async Task A_close_ends_the_session_and_a_second_close_for_the_same_id_answers_gone()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        await rig.OpenAsync(sessionId);

        await rig.CloseAsync(sessionId).GuardedAsync("the close");
        var again = () => rig.CloseAsync(sessionId);

        rig.Handles.Should().Be(0);
        rig.Pool.Calls.CountOf(CameraTargets.Close).Should().Be(1);
        (await again.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolForwardCodes.Gone);
    }

    [Fact]
    public async Task A_refresh_closes_the_sessions_of_a_forwarder_that_is_not_running_and_keeps_the_others()
    {
        await using var rig = await HostRig.StartAsync();
        var gone = Guid.NewGuid();
        await rig.OpenAsync(gone);
        var other = new ReplicaProcess("other", Guid.NewGuid());
        var kept = Guid.NewGuid();
        await rig.Sessions.RunAsync(
            rig.Request(CameraTargets.Open, JsonSerializer.SerializeToElement(
                new RemoteWebRtcOpenRequest(other, "plain", kept), PoolForwardJsonContext.Default.RemoteWebRtcOpenRequest)),
            CancellationToken.None).GuardedAsync("the second open");

        rig.Sessions.OnRefreshed(new RemoteRefresh(new HashSet<Guid> { other.ProcessId }, new Dictionary<string, Guid>()));
        await rig.WaitForCallbacksAsync(1);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the pool session to be closed");
        await rig.SettleAsync();

        rig.Handles.Should().Be(1);
        rig.Callbacks.Should().ContainSingle().Which.SessionId.Should().Be(gone);
        SignalOf(rig.Callbacks.Single()).Kind.Should().Be(CameraSignalKind.End);
        rig.Pool.Calls.RequestsTo<WebRtcSessionRef>(CameraTargets.Close).Single().SessionId.Should().Be(gone);
        await rig.SendAsync(kept, Candidate("still")).GuardedAsync("a send on the kept session");
    }

    [Fact]
    public async Task A_callback_too_large_for_the_relay_ends_the_session_without_sending_it()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        rig.Relay.RequestSize(Arg.Any<string>(), Arg.Any<string>(), true).Returns(call => call.ArgAt<string>(1).Contains("Candidate") ? 1024 * 1024 + 1 : 100);
        await rig.OpenAsync(sessionId);

        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.WaitForCallbacksAsync(1);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the pool session to be closed");
        await rig.SettleAsync();

        var sent = rig.Callbacks.Single();
        SignalOf(sent).Kind.Should().Be(CameraSignalKind.End);
        rig.Handles.Should().Be(0);
    }

    [Fact]
    public async Task A_refused_open_is_answered_not_opened_and_leaves_no_session_behind()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();

        var answer = await rig.OpenAsync(sessionId, "refuse");

        (answer.Opened, answer.Reason, answer.Detail).Should().Be((false, CameraEndReasonWire.Busy, "device busy detail"));
        rig.Handles.Should().Be(0);
        (await rig.CloseAsync(sessionId).Succeeded()).Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_that_answers_not_supported_to_the_open_is_answered_not_opened()
    {
        await using var rig = await HostRig.StartAsync(config: ("webrtc", "none"));

        var answer = await rig.OpenAsync(Guid.NewGuid(), "plain");

        answer.Opened.Should().BeFalse();
        rig.Handles.Should().Be(0);
    }

    [Fact]
    public async Task An_open_of_an_instance_that_is_not_a_camera_source_fails_as_not_supported()
    {
        await using var rig = await HostRig.StartAsync();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(rig.Instance.InstanceId).Returns(Substitute.For<Reeve.PluginAbstractions.IReevePlugin>());
        var sessions = new RemoteWebRtcHostSessions(rig.Relay, new Lazy<IPluginInstanceManager>(manager), TimeProvider.System, NullLoggerFactory.Instance);
        var body = JsonSerializer.SerializeToElement(
            new RemoteWebRtcOpenRequest(Forwarder, "plain", Guid.NewGuid()), PoolForwardJsonContext.Default.RemoteWebRtcOpenRequest);

        var open = () => sessions.RunAsync(rig.Request(CameraTargets.Open, body), CancellationToken.None);

        (await open.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.PluginNotSupported);
    }

    [Fact]
    public async Task A_close_that_arrives_while_the_open_is_in_flight_disposes_the_session_when_the_open_returns()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        var hold = rig.Pool.Calls.HoldCalls(CameraTargets.Open);

        var open = rig.OpenAsync(sessionId);
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Open).GuardedAsync("the open call to be sent");
        var closed = await rig.CloseAsync(sessionId).Succeeded();
        hold.Release();
        var answer = await open.GuardedAsync("the open to return");
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the late session to be closed in the pool");
        await rig.SettleAsync();

        closed.Should().BeTrue();
        answer.Opened.Should().BeFalse();
        rig.Handles.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_delivery_of_the_end_signal_itself_is_not_followed_by_another_end()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        rig.AnswerAll(PoolCallbackStatus.UnknownSession);
        await rig.OpenAsync(sessionId);

        rig.Pool.Bindings.Unbind(rig.Binding);
        await rig.WaitForCallbacksAsync(1);
        await rig.SettleAsync();

        rig.Callbacks.Should().ContainSingle();
    }

    [Fact]
    public async Task A_stop_waits_for_the_closes_in_flight_no_longer_than_the_close_bound_and_does_not_throw()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        rig.AnswerAll(PoolCallbackStatus.UnknownSession);
        var hold = rig.Pool.Calls.HoldCalls(CameraTargets.Close);
        await rig.OpenAsync(sessionId);
        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the close to start");

        var stop = rig.Sessions.StopAsync(CancellationToken.None);
        stop.IsCompleted.Should().BeFalse();
        rig.Time.Advance(Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.PooledWebRtcSession.CloseBound);

        var finished = async () => await stop.GuardedAsync("the stop to give up waiting");
        await finished.Should().NotThrowAsync();
        hold.Release();
        await rig.SettleAsync();
    }

    [Fact]
    public async Task A_stop_that_is_cancelled_does_not_throw()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        rig.AnswerAll(PoolCallbackStatus.UnknownSession);
        var hold = rig.Pool.Calls.HoldCalls(CameraTargets.Close);
        await rig.OpenAsync(sessionId);
        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the close to start");
        using var cancellation = new CancellationTokenSource();

        var stop = rig.Sessions.StopAsync(cancellation.Token);
        await cancellation.CancelAsync();

        var finished = async () => await stop.GuardedAsync("the stop to end");
        await finished.Should().NotThrowAsync();
        hold.Release();
        await rig.SettleAsync();
    }

    [Fact]
    public async Task An_open_with_an_empty_session_id_is_refused_as_malformed()
    {
        await using var rig = await HostRig.StartAsync();

        var open = () => rig.OpenAsync(Guid.Empty);

        (await open.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        rig.Handles.Should().Be(0);
    }

    [Fact]
    public async Task A_payload_that_cannot_be_built_ends_the_session_and_does_not_throw_into_the_pump()
    {
        await using var rig = await HostRig.StartAsync();
        var sessionId = Guid.NewGuid();
        rig.Relay.RequestSize(Arg.Any<string>(), Arg.Any<string>(), true).Returns(_ => throw new InvalidOperationException("sealing failed"));
        await rig.OpenAsync(sessionId);

        await rig.PluginRaisesAsync(sessionId, Candidate("a"));
        await rig.Pool.Calls.WaitForCallAsync(CameraTargets.Close).GuardedAsync("the pool session to be closed");
        await rig.SettleAsync();

        rig.Callbacks.Should().BeEmpty();
        rig.Handles.Should().Be(0);
    }

    [Fact]
    public async Task The_host_side_targets_are_the_open_send_and_close_of_a_camera_and_nothing_else()
    {
        await using var rig = await HostRig.StartAsync();

        rig.Sessions.Handles(CameraTargets.Open).Should().BeTrue();
        rig.Sessions.Handles(CameraTargets.Send).Should().BeTrue();
        rig.Sessions.Handles(CameraTargets.Close).Should().BeTrue();
        rig.Sessions.Handles(CameraTargets.CanNegotiate).Should().BeFalse();
        rig.Sessions.Handles(CameraTargets.MediaOrigin).Should().BeFalse();
    }
}

internal sealed class CapturingLoggers(List<string> warnings) : Microsoft.Extensions.Logging.ILoggerFactory
{
    public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
    {
    }

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Capture(warnings);

    public void Dispose()
    {
    }

    private sealed class Capture(List<string> warnings) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                lock (warnings)
                {
                    warnings.Add(formatter(state, exception));
                }
            }
        }
    }
}

internal static class RemoteWebRtcHostTestExtensions
{
    public static async Task<bool> Succeeded(this Task<JsonElement> call)
    {
        try
        {
            await call;
            return true;
        }
        catch (PoolCallException)
        {
            return false;
        }
    }
}
