using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationHandoverTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly Guid Session = Guid.NewGuid();

    private readonly List<string> _sink = [];
    private readonly ManualTimers _time = new();
    private readonly ObservationLocalSessions _localSessions = new(TimeProvider.System);
    private readonly ObservationDispatchGate _gate;
    private readonly RecordingConsumer _consumer = new();
    private readonly FakeReaders _readers = new();
    private readonly TaskCompletionSource<ObservationOpen?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _openFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reopened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ObservationMeterProbe _probe = new();
    private long _q;
    private ObservationProcessBudget _budget = new(64 * WorkloadObservationReplicationOptions.MiB);

    private IAdapterObservationConsumer? Resolved { get; set; }

    private long ResolvedIncarnation { get; set; }

    public ObservationHandoverTests() =>
        _gate = new ObservationDispatchGate(Microsoft.Extensions.Options.Options.Create(
            new WorkloadObservationReplicationOptions()), TimeProvider.System, _probe.Metrics,
            NullLogger<ObservationDispatchGate>.Instance);

    public void Dispose() => _probe.Dispose();

    [Fact]
    public async Task A_drain_that_runs_out_of_time_records_a_timeout_and_an_owner_that_cannot_vouch()
    {
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);
        await Eventually(() => _time.Created > 0, "the drain timeout was armed");

        _time.FireAll();
        await running.WaitAsync(Deadline);

        Outcome().Should().Be(ObservationHandover.TimeoutOutcome);
        _probe.Collect();
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should().ContainSingle(m =>
            m.Tag("side") == ObservationMetrics.OwnerSide && m.Tag("workload") == "wl-1" && m.Value == 1);
    }

    [Fact]
    public async Task A_buffer_that_fills_during_the_drain_records_buffer_full()
    {
        var handover = Build(bufferBytes: 512);
        var running = handover.RunAsync(CancellationToken.None);

        await handover.TryBufferAsync(Frame("m1", payloadChars: 100), NextQ(), () => Dispatch("m1"));
        await handover.TryBufferAsync(Frame("m2", payloadChars: 100), NextQ(), () => Dispatch("m2"));
        await running.WaitAsync(Deadline);

        Outcome().Should().Be(ObservationHandover.BufferFullOutcome);
    }

    [Fact]
    public async Task A_poll_that_fails_during_the_drain_records_a_redis_error()
    {
        _readers.Failure = new InvalidOperationException("redis is gone");
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);

        _opened.TrySetResult(new ObservationOpen(StreamId.Parse("5-0"), PriorClosed: true));
        await running.WaitAsync(Deadline);

        Outcome().Should().Be(ObservationHandover.RedisErrorOutcome);
    }

    [Fact]
    public async Task A_drain_with_nothing_to_prove_records_a_forced_handover()
    {
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);

        _opened.TrySetResult(null);
        await running.WaitAsync(Deadline);

        Outcome().Should().Be(ObservationHandover.ForcedOutcome);
        _probe.TagValues().Should().NotBeEmpty().And.OnlyContain(value => !IsInstanceId(value));
    }

    [Fact]
    public async Task What_the_buffer_held_reaches_the_sink_in_arrival_order_and_costs_nothing_afterwards()
    {
        var handover = Build();

        (await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"))).Should().BeTrue();
        (await handover.TryBufferAsync(Frame("m2"), NextQ(), () => Dispatch("m2"))).Should().BeTrue();
        (await handover.TryBufferAsync(Frame("m3"), NextQ(), () => Dispatch("m3"))).Should().BeTrue();
        Sunk().Should().BeEmpty("nothing reaches the plugin while the drain is still running");
        handover.BufferedBytes.Should().BeGreaterThan(0);

        await handover.ReleaseAsync(flush: true).WaitAsync(Deadline);

        Sunk().Should().Equal("m1", "m2", "m3");
        handover.BufferedBytes.Should().Be(0);
        _budget.UsedBytes.Should().Be(0, "a released buffer gives the process its bytes back");
    }

    [Fact]
    public async Task A_frame_that_arrives_during_the_release_still_reaches_the_sink_behind_the_ones_that_waited()
    {
        var handover = Build();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), async () =>
        {
            entered.TrySetResult();
            await holding.Task;
            await Dispatch("m1");
        });

        var releasing = handover.ReleaseAsync(flush: true);
        await entered.Task.WaitAsync(Deadline);
        var arriving = handover.TryBufferAsync(Frame("m2"), NextQ(), () => Dispatch("m2")).AsTask();
        arriving.IsCompleted.Should().BeFalse("a frame that arrives mid-release may not overtake the ones released");

        holding.TrySetResult();
        (await arriving.WaitAsync(Deadline)).Should().BeFalse("the caller dispatches it itself, once the buffer is empty");
        await releasing.WaitAsync(Deadline);
        await Dispatch("m2");

        Sunk().Should().Equal("m1", "m2");
    }

    [Fact]
    public async Task A_full_session_buffer_releases_early_tells_the_plugin_and_keeps_arrival_order()
    {
        var handover = Build(bufferBytes: 512);

        (await handover.TryBufferAsync(Frame("m1", payloadChars: 100), NextQ(), () => Dispatch("m1"))).Should().BeTrue();
        (await handover.TryBufferAsync(Frame("m2", payloadChars: 100), NextQ(), () => Dispatch("m2"))).Should()
            .BeFalse("the second frame does not fit, so the buffer is released instead of growing");
        await Dispatch("m2");

        Sunk().Should().Equal("m1", "m2");
        handover.Released.Should().BeTrue();
        _consumer.Gaps.Should().Equal(ObservationGapReason.OwnerIncomplete);
    }

    [Fact]
    public async Task A_full_process_buffer_releases_early_too()
    {
        _budget = new ObservationProcessBudget(400);
        var handover = Build();

        (await handover.TryBufferAsync(Frame("m1", payloadChars: 100), NextQ(), () => Dispatch("m1"))).Should().BeTrue();
        (await handover.TryBufferAsync(Frame("m2", payloadChars: 100), NextQ(), () => Dispatch("m2"))).Should().BeFalse();
        await Dispatch("m2");

        Sunk().Should().Equal("m1", "m2");
        _consumer.Gaps.Should().Equal(ObservationGapReason.OwnerIncomplete);
        _budget.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_frame_the_plugin_never_sees_goes_straight_through()
    {
        var handover = Build();

        foreach (var type in new[]
                 {
                     SessionFrameType.CommandResponse, SessionFrameType.Heartbeat, SessionFrameType.Ack,
                     SessionFrameType.Hello, SessionFrameType.Close,
                 })
            (await handover.TryBufferAsync(Frame("m1") with { Type = type }, NextQ(), () => Dispatch("m1"))).Should().BeFalse();

        handover.BufferedCount.Should().Be(0);
        handover.Released.Should().BeFalse("a frame that was never held back is no reason to give up the drain");
    }

    [Fact]
    public async Task A_release_that_drops_dispatches_nothing_and_returns_the_bytes()
    {
        var handover = Build();
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));

        await handover.ReleaseAsync(flush: false).WaitAsync(Deadline);

        Sunk().Should().BeEmpty("a session that has stopped taking frames dispatches nothing late");
        handover.BufferedCount.Should().Be(0);
        _budget.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_drop_answers_with_the_lowest_sequence_number_it_held_and_hands_back_only_what_it_dropped()
    {
        using var live = _localSessions.Enter(Instance, Session);
        var handover = Build();
        await handover.TryBufferAsync(Frame("m1"), 7, () => Dispatch("m1"));
        await handover.TryBufferAsync(Frame("m2"), 8, () => Dispatch("m2"));

        var dropped = await handover.ReleaseAsync(flush: false).WaitAsync(Deadline);

        dropped.Should().Be(7, "no checkpoint of this session may claim the sequence numbers it dropped");
        _localSessions.Produced(Instance, Session, 7).Should()
            .BeFalse("what was dropped is still in the stream, so a recovery must be allowed to deliver it");
        _localSessions.Produced(Instance, Session, 8).Should().BeFalse();
        _localSessions.Produced(Instance, Session, 6).Should().BeTrue("the plugin applied everything before the hole itself");
    }

    [Fact]
    public async Task A_flush_answers_that_nothing_was_dropped()
    {
        var handover = Build();
        await handover.TryBufferAsync(Frame("m1"), 3, () => Dispatch("m1"));

        var dropped = await handover.ReleaseAsync(flush: true).WaitAsync(Deadline);

        dropped.Should().Be(0);
        Sunk().Should().Equal("m1");
    }

    [Fact]
    public async Task A_cancelled_session_drops_what_the_buffer_holds()
    {
        var handover = Build();
        using var stopping = new CancellationTokenSource();
        var running = handover.RunAsync(stopping.Token);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));

        await stopping.CancelAsync();
        await running.WaitAsync(Deadline);

        Sunk().Should().BeEmpty();
        handover.Released.Should().BeTrue();
        _consumer.Gaps.Should().BeEmpty("a session that is ending has no owner left to report an incomplete view to");
    }

    [Fact]
    public async Task A_drain_that_runs_out_of_time_releases_the_buffer_and_reports_the_owner_incomplete()
    {
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));

        await Eventually(() => _time.Created > 0, "the drain timeout was armed");
        _time.FireAll();
        await running.WaitAsync(Deadline);

        Sunk().Should().Equal("m1");
        _consumer.Gaps.Should().Equal(ObservationGapReason.OwnerIncomplete);
        handover.OwnerComplete.Should().BeFalse();
    }

    [Fact]
    public async Task An_open_that_could_not_reach_redis_releases_the_buffer_without_waiting_out_the_drain()
    {
        var handover = Build();
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));
        var running = handover.RunAsync(CancellationToken.None);

        _openFailed.TrySetResult();
        await running.WaitAsync(Deadline);

        Sunk().Should().Equal("m1");
        _consumer.Gaps.Should().Equal(ObservationGapReason.OwnerIncomplete);
        handover.OwnerComplete.Should().BeFalse();
    }

    [Fact]
    public async Task A_session_whose_chain_never_opened_reports_the_owner_incomplete()
    {
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));

        _opened.TrySetResult(null);
        await running.WaitAsync(Deadline);

        Sunk().Should().Equal("m1");
        _consumer.Gaps.Should().Equal(ObservationGapReason.OwnerIncomplete);
    }

    [Fact]
    public async Task A_plugin_replaced_under_the_handover_is_never_told_its_view_may_be_holed()
    {
        var replacement = new RecordingConsumer();
        Resolved = replacement;
        ResolvedIncarnation = 1;
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));

        _opened.TrySetResult(null);
        await running.WaitAsync(Deadline);

        Sunk().Should().Equal("m1");
        _consumer.Gaps.Should().BeEmpty("the load this handover was built on is nobody's plugin now");
        replacement.Gaps.Should().BeEmpty("a load the handover was not built on is not told either");
        handover.OwnerComplete.Should().BeFalse();
        handover.Settled.Should().BeFalse("a drain that proved nothing settles nothing");
    }

    [Fact]
    public async Task A_poll_the_drain_asks_for_that_fails_releases_the_buffer_and_reports_the_owner_incomplete()
    {
        _readers.Failure = new InvalidOperationException("redis is gone");
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));
        _opened.TrySetResult(new ObservationOpen(StreamId.Parse("5-0"), PriorClosed: true));

        await running.WaitAsync(Deadline);

        Sunk().Should().Equal("m1");
        _consumer.Gaps.Should().Equal(ObservationGapReason.OwnerIncomplete);
    }

    [Fact]
    public async Task The_drain_waits_for_an_older_local_loop_of_the_instance_to_exit()
    {
        var older = _localSessions.Enter(Instance, Guid.NewGuid());
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), () => Dispatch("m1"));
        _opened.TrySetResult(new ObservationOpen(StreamId.Parse("5-0"), PriorClosed: true));

        await Eventually(() => _localSessions.PendingWaiters == 1, "the drain waiting on the older loop");
        running.IsCompleted.Should().BeFalse("the older loop could still be inside the plugin");
        Sunk().Should().BeEmpty();

        older.Dispose();
        await running.WaitAsync(Deadline);

        Sunk().Should().Equal("m1");
    }

    [Fact]
    public async Task The_frames_the_handover_releases_never_run_beside_a_call_that_holds_the_instances_gate()
    {
        var handover = Build();
        var running = handover.RunAsync(CancellationToken.None);
        await handover.TryBufferAsync(Frame("m1"), NextQ(), async () =>
        {
            using var lease = await _gate.EnterAsync(Instance, ObservationTestTelemetry.Workload, CancellationToken.None);
            await Dispatch("m1");
        });

        var holder = await _gate.EnterAsync(Instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        _opened.TrySetResult(null);
        await Eventually(() => _gate.Waiting > 0, "the release waiting on the gate");
        Sunk().Should().BeEmpty("an older loop still holds the gate");

        holder.Dispose();
        await running.WaitAsync(Deadline);

        Sunk().Should().Equal("m1");
    }

    private ObservationHandover Build(long bufferBytes = 16 * WorkloadObservationReplicationOptions.MiB)
    {
        var options = new WorkloadObservationReplicationOptions
        {
            HandoverBufferBytes = bufferBytes,
            HandoverBufferProcessBytes = _budget.CapacityBytes,
            HandoverGraceMilliseconds = 100,
            HandoverDrainTimeoutSeconds = 1,
        };
        return new ObservationHandover(Session,
            new ObservationConsumerTarget(new WorkloadInstanceRef(Instance, "wl-1"), Instance, 0, _consumer), Resolver(), null, _gate,
            _localSessions, _readers, new ObservationOpenSignal(_opened.Task, _openFailed.Task, _reopened.Task),
            _time.GetTimestamp(), _budget, options, _time, _probe.Metrics, NullLogger.Instance);
    }

    private IObservationOptInResolver Resolver()
    {
        var resolver = Substitute.For<IObservationOptInResolver>();
        resolver.ResolveConsumerAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            _ => new ValueTask<ObservationConsumerTarget?>(
                new ObservationConsumerTarget(new WorkloadInstanceRef(Instance, "wl-1"), Instance, ResolvedIncarnation, Resolved ?? _consumer)));
        return resolver;
    }

    private long NextQ() => Interlocked.Increment(ref _q);

    private static bool IsInstanceId(string value) => Guid.TryParse(value, out _);

    private string Outcome()
    {
        var recorded = _probe.Seen(ObservationMetrics.HandoverSeconds);
        recorded.Should().ContainSingle("a handover ends once");
        recorded[0].Tag("workload").Should().Be("wl-1");
        return recorded[0].Tag("outcome");
    }

    private static SessionEnvelope Frame(string messageId, int payloadChars = 4) =>
        new(messageId, SessionFrameType.Data, JsonDocument.Parse($"\"{new string('x', payloadChars)}\"").RootElement,
            SessionDataKinds.State);

    private Task Dispatch(string messageId)
    {
        lock (_sink) _sink.Add(messageId);
        return Task.CompletedTask;
    }

    private IReadOnlyList<string> Sunk()
    {
        lock (_sink) return _sink.ToList();
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        try { await Spin.UntilAsync(condition, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { }

        condition().Should().BeTrue($"the test needs {what}");
    }

    private sealed class FakeReaders : IObservationReaders
    {
        public Exception? Failure { get; set; }

        public ObservationInstanceReader? Find(Guid instanceId) => null;

        public Task RefreshNowAsync(CancellationToken ct) => Failure is null ? Task.CompletedTask : Task.FromException(Failure);

        public async Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct)
        {
            await RefreshNowAsync(ct).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class RecordingConsumer : IAdapterObservationConsumer
    {
        private readonly ConcurrentQueue<ObservationGapReason> _gaps = new();

        public IReadOnlyList<ObservationGapReason> Gaps => _gaps.ToList();

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string>();
        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.State;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
        {
            _gaps.Enqueue(gap.Reason);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ManualTimers : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private int _created;

        public int Created => Volatile.Read(ref _created);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            Interlocked.Increment(ref _created);
            lock (_timers) _timers.Add(timer);
            return timer;
        }

        public void FireAll()
        {
            List<ManualTimer> due;
            lock (_timers)
            {
                due = [.. _timers];
                _timers.Clear();
            }

            foreach (var timer in due) timer.Fire();
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0) callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
