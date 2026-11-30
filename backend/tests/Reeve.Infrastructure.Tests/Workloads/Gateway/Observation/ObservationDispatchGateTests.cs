using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationDispatchGateTests
{
    private readonly ManualTimers _time = new();
    private readonly ObservationDispatchGate _gate;

    public ObservationDispatchGateTests() => _gate = Build(_time, NullLogger<ObservationDispatchGate>.Instance);

    private static ObservationDispatchGate Build(TimeProvider time, ILogger<ObservationDispatchGate> logger,
        ObservationMetrics? metrics = null) =>
        new(Microsoft.Extensions.Options.Options.Create(new WorkloadObservationReplicationOptions()), time,
            metrics ?? ObservationTestTelemetry.Metrics(), logger);

    [Fact]
    public async Task Leases_for_the_same_instance_never_overlap()
    {
        var instance = Guid.NewGuid();
        var first = await _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);

        var second = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        second.IsCompleted.Should().BeFalse();

        first.Dispose();
        using var secondLease = await second;
        _gate.TrackedInstances.Should().Be(1);
    }

    [Fact]
    public async Task Leases_for_different_instances_overlap()
    {
        using var first = await _gate.EnterAsync(Guid.NewGuid(), ObservationTestTelemetry.Workload, CancellationToken.None);

        var second = _gate.EnterAsync(Guid.NewGuid(), ObservationTestTelemetry.Workload, CancellationToken.None);

        second.IsCompleted.Should().BeTrue();
        (await second).Dispose();
    }

    [Fact]
    public async Task A_cancelled_waiter_throws_and_does_not_block_later_entrants()
    {
        var instance = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        var holder = await _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var cancelled = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, cts.Token).AsTask();

        await cts.CancelAsync();

        await cancelled.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        holder.Dispose();
        var later = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        later.IsCompleted.Should().BeTrue();
        (await later).Dispose();
        _gate.TrackedInstances.Should().Be(0);
    }

    [Fact]
    public async Task An_already_cancelled_token_is_refused_even_when_the_gate_is_free()
    {
        var instance = Guid.NewGuid();

        await _gate.Invoking(g => g.EnterAsync(instance, ObservationTestTelemetry.Workload, new CancellationToken(true)).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();

        _gate.TrackedInstances.Should().Be(0);
    }

    [Fact]
    public async Task Waiters_enter_one_at_a_time_and_every_entry_is_forgotten_afterwards()
    {
        var instance = Guid.NewGuid();
        var other = Guid.NewGuid();
        var inside = 0;
        var maxInside = 0;

        async Task Enter(Guid id)
        {
            using var lease = await _gate.EnterAsync(id, ObservationTestTelemetry.Workload, CancellationToken.None);
            if (id != instance) return;
            var now = Interlocked.Increment(ref inside);
            if (now > maxInside) maxInside = now;
            await Task.Yield();
            Interlocked.Decrement(ref inside);
        }

        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => Enter(i % 4 == 0 ? other : instance))));

        maxInside.Should().Be(1);
        _gate.TrackedInstances.Should().Be(0);
    }

    [Fact]
    public async Task Disposing_a_lease_twice_releases_once()
    {
        var instance = Guid.NewGuid();
        var first = await _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var second = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();

        first.Dispose();
        var secondLease = await second;
        first.Dispose();

        var third = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        third.IsCompleted.Should().BeFalse();
        secondLease.Dispose();
        (await third).Dispose();
        _gate.TrackedInstances.Should().Be(0);
    }

    [Fact]
    public async Task A_holder_that_keeps_a_waiter_past_the_limit_is_given_up_on_once_and_later_entrants_do_not_wait_for_it()
    {
        var instance = Guid.NewGuid();
        var hung = await _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var waiter = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        waiter.IsCompleted.Should().BeFalse();
        _gate.GateTimeouts.Should().Be(0);

        _time.FireAll();

        var bypassing = await waiter.WaitAsync(TimeSpan.FromSeconds(20));
        _gate.GateTimeouts.Should().Be(1);
        var queued = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        queued.IsCompleted.Should().BeFalse("entrants after the hung holder still exclude each other");
        bypassing.Dispose();
        (await queued.WaitAsync(TimeSpan.FromSeconds(20))).Dispose();
        var later = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        later.IsCompleted.Should().BeTrue("nothing waits for the hung holder again");
        (await later).Dispose();

        hung.Dispose();
        _gate.GateTimeouts.Should().Be(1);
        _gate.TrackedInstances.Should().Be(0);
        var afterwards = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        afterwards.IsCompleted.Should().BeTrue("the hung holder's release leaves the gate free, not over-released");
        var excluded = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        excluded.IsCompleted.Should().BeFalse();
        (await afterwards).Dispose();
        (await excluded.WaitAsync(TimeSpan.FromSeconds(20))).Dispose();
    }

    [Fact]
    public async Task Every_waiter_on_a_holder_that_was_given_up_on_moves_on_without_its_own_timeout()
    {
        var instance = Guid.NewGuid();
        using var hung = await _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var first = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        var second = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();

        _time.FireFirst();

        var entered = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(20));
        _gate.GateTimeouts.Should().Be(1);
        var other = entered == first ? second : first;
        other.IsCompleted.Should().BeFalse("the two waiters now exclude each other on a fresh gate");
        (await entered).Dispose();
        (await other.WaitAsync(TimeSpan.FromSeconds(20))).Dispose();
        _gate.GateTimeouts.Should().Be(1);
    }

    [Fact]
    public async Task A_waiter_granted_the_gate_after_it_was_given_up_on_hands_it_back_and_waits_on_the_fresh_one()
    {
        var instance = Guid.NewGuid();
        IDisposable? hung = null;
        var gate = Build(_time, new OnWarning(() => hung!.Dispose()));
        hung = await gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var first = gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        var second = gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        _time.Created.Should().Be(2);

        _time.FireFirst();

        await EventuallyAsync(() => (first.IsCompleted && second.IsCompleted) || (first.IsCompleted ^ second.IsCompleted && _time.Created == 3));
        (first.IsCompleted && second.IsCompleted).Should().BeFalse("a waiter holding the given-up gate would overlap the fresh one");
        gate.GateTimeouts.Should().Be(1);
        var entered = first.IsCompleted ? first : second;
        var waiting = first.IsCompleted ? second : first;
        var later = gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();
        later.IsCompleted.Should().BeFalse();
        (await entered).Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(20))).Dispose();
        (await later.WaitAsync(TimeSpan.FromSeconds(20))).Dispose();
        gate.TrackedInstances.Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_a_waiter_before_the_limit_still_throws_and_counts_no_timeout()
    {
        var instance = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        using var holder = await _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var cancelled = _gate.EnterAsync(instance, ObservationTestTelemetry.Workload, cts.Token).AsTask();

        await cts.CancelAsync();
        _time.FireAll();

        await cancelled.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        _gate.GateTimeouts.Should().Be(0);
    }

    private static Task EventuallyAsync(Func<bool> condition) => Spin.UntilAsync(condition, TimeSpan.FromSeconds(20));

    private sealed class OnWarning(Action action) : ILogger<ObservationDispatchGate>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) action();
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

        public void FireFirst()
        {
            ManualTimer first;
            lock (_timers)
            {
                first = _timers[0];
                _timers.RemoveAt(0);
            }
            first.Fire();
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
