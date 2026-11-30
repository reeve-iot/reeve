using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerRunAdmissionOrderTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly ParkingClock _clock = new();
    private readonly PrivateMeterFactory _meters = new();
    private readonly List<TriggerRunDispatcher> _dispatchers = [];
    private readonly TaskCompletionSource _blockNotification = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task The_second_fire_of_one_automation_waits_for_the_first_to_be_admitted()
    {
        var dispatcher = await StartAsync(maxConcurrent: 4, queueCapacity: 10);
        var automationId = Guid.NewGuid();
        var first = new RecordingFire();
        var second = new RecordingFire();

        Enqueue(dispatcher, automationId, first);
        await first.Started.WaitAsync(Patience);
        Enqueue(dispatcher, automationId, second);

        await _clock.UntilParkedAsync(1);
        second.Started.IsCompleted.Should().BeFalse("the first fire has not been admitted yet");

        first.Admit();
        await second.Started.WaitAsync(Patience);

        first.Release();
        second.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_fire_of_another_automation_is_not_held_behind_it()
    {
        var dispatcher = await StartAsync(maxConcurrent: 4, queueCapacity: 10);
        var held = new RecordingFire();
        var other = new RecordingFire();

        Enqueue(dispatcher, Guid.NewGuid(), held);
        await held.Started.WaitAsync(Patience);
        Enqueue(dispatcher, Guid.NewGuid(), other);

        await other.Started.WaitAsync(Patience);

        held.Admit();
        held.Release();
        other.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_run_that_never_reaches_admission_lets_the_next_fire_go_when_it_ends()
    {
        var dispatcher = await StartAsync(maxConcurrent: 4, queueCapacity: 10);
        var automationId = Guid.NewGuid();
        var refused = new RecordingFire();
        var next = new RecordingFire();

        Enqueue(dispatcher, automationId, refused);
        await refused.Started.WaitAsync(Patience);
        Enqueue(dispatcher, automationId, next);

        refused.Release();
        await next.Started.WaitAsync(Patience);

        next.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_run_that_throws_lets_the_next_fire_go()
    {
        var dispatcher = await StartAsync(maxConcurrent: 4, queueCapacity: 10);
        var automationId = Guid.NewGuid();
        var next = new RecordingFire();

        dispatcher.TryEnqueueFire(
            automationId, Guid.NewGuid(), _ => Task.CompletedTask,
            (_, _) => throw new InvalidOperationException("boom")).Should().BeTrue();
        Enqueue(dispatcher, automationId, next);

        await next.Started.WaitAsync(Patience);
        next.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_fire_dropped_by_a_full_lane_still_holds_the_fires_queued_after_it()
    {
        using var drops = new DropCounter(_meters);
        using var unordered = new DropCounter(_meters, "reeve_trigger_runs_unordered_total");
        var dispatcher = await StartAsync(maxConcurrent: 4, queueCapacity: 1);
        var automationId = Guid.NewGuid();
        var running = new RecordingFire();
        var later = new RecordingFire();

        Enqueue(dispatcher, automationId, running);
        await running.Started.WaitAsync(Patience);

        var offChainRuns = 0;
        TriggerRunDispatcher.QueuedRun offChainRun = (_, _) =>
        {
            Interlocked.Increment(ref offChainRuns);
            return Task.CompletedTask;
        };
        var held = new List<BlockingLookup>();
        for (var worker = 0; worker < TriggerRunDispatcher.NotificationWorkers; worker++)
        {
            var lookup = new BlockingLookup();
            held.Add(lookup);
            dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), lookup.RunAsync, offChainRun)
                .Should().BeTrue();
            await lookup.Started.WaitAsync(Patience);
        }

        dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask, offChainRun)
            .Should().BeTrue("one fire fits in the lane");
        dispatcher.TryEnqueueFire(automationId, Guid.NewGuid(), _ => Task.CompletedTask, (_, _) => Task.CompletedTask)
            .Should().BeFalse();
        drops.For(DomainMetrics.TriggerRunDropReason.NotificationQueueFull).Should().Be(1);

        foreach (var lookup in held) lookup.Release();
        await CountingTime.UntilAsync(
            () => Volatile.Read(ref offChainRuns) + drops.For(DomainMetrics.TriggerRunDropReason.QueueFull)
                == TriggerRunDispatcher.NotificationWorkers + 1,
            "the runs queued ahead of the next fire have left the run lane");
        await EnqueueWhenThereIsRoomAsync(dispatcher, automationId, later);
        await _clock.UntilParkedAsync(1);
        unordered.For("").Should().Be(0, "nothing has given up waiting, so a start here would be the chain's fault");
        later.Started.IsCompleted.Should().BeFalse(
            "the dropped fire must not hand the next one an empty chain to overtake the running fire with");

        running.Admit();
        await later.Started.WaitAsync(Patience);

        running.Release();
        later.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_predecessor_that_is_never_admitted_holds_its_successor_only_for_the_wait()
    {
        using var unordered = new DropCounter(_meters, "reeve_trigger_runs_unordered_total");
        var dispatcher = await StartAsync(maxConcurrent: 4, queueCapacity: 10, admissionOrderWaitSeconds: 1);
        var automationId = Guid.NewGuid();
        var stuck = new RecordingFire();
        var next = new RecordingFire();

        Enqueue(dispatcher, automationId, stuck);
        await stuck.Started.WaitAsync(Patience);
        Enqueue(dispatcher, automationId, next);

        await _clock.UntilParkedAsync(1);
        next.Started.IsCompleted.Should().BeFalse("the window has not passed yet");

        var waited = await _clock.AdvanceUntilAsync(next.Started, TriggerRunDispatcher.RequeueGrace);
        waited.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1), "the successor holds for the whole window")
            .And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(1) + TriggerRunDispatcher.RequeueGrace,
                "the wait is bounded by the window");
        unordered.For("").Should().Be(1, "a run admitted out of order is counted, not only logged");

        stuck.Release();
        next.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_run_waiting_for_its_predecessor_does_not_hold_the_worker_that_predecessor_needs()
    {
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 10);
        var automationId = Guid.NewGuid();
        var first = new RecordingFire();
        var second = new RecordingFire();

        var firstTicket = dispatcher.TryEnqueueFire(
            automationId, Guid.NewGuid(), _ => _blockNotification.Task, first.RunAsync);
        firstTicket.Should().BeTrue();
        Enqueue(dispatcher, automationId, second);

        await _clock.UntilParkedAsync(1);
        second.Started.IsCompleted.Should().BeFalse("the first fire has not been admitted");

        _blockNotification.TrySetResult();
        await CountingTime.UntilAsync(() => dispatcher.QueuedRuns == 1, "the first fire's run reaches the lane");
        _clock.Advance(TriggerRunDispatcher.RequeueGrace);
        await first.Started.WaitAsync(Patience);
        first.Admit();
        first.Release();

        await second.Started.WaitAsync(Patience);
        second.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task Stopping_releases_a_fire_still_waiting_for_its_predecessor()
    {
        var dispatcher = await StartAsync(maxConcurrent: 4, queueCapacity: 10);
        var automationId = Guid.NewGuid();
        var stuck = new RecordingFire();
        var waiting = new RecordingFire();

        Enqueue(dispatcher, automationId, stuck);
        await stuck.Started.WaitAsync(Patience);
        Enqueue(dispatcher, automationId, waiting);
        await _clock.UntilParkedAsync(1);

        await dispatcher.StopAsync(CancellationToken.None).WaitAsync(Patience);

        waiting.Started.IsCompleted.Should().BeFalse("a stopping host does not start a run that was still waiting");
        stuck.SawCancellation.Should().BeTrue();
    }

    private static async Task EnqueueWhenThereIsRoomAsync(
        TriggerRunDispatcher dispatcher, Guid automationId, RecordingFire fire)
    {
        await Spin.UntilAsync(
            () => dispatcher.TryEnqueueFire(automationId, Guid.NewGuid(), _ => Task.CompletedTask, fire.RunAsync),
            Patience);
    }

    private static void Enqueue(TriggerRunDispatcher dispatcher, Guid automationId, RecordingFire fire) =>
        dispatcher.TryEnqueueFire(automationId, Guid.NewGuid(), _ => Task.CompletedTask, fire.RunAsync)
            .Should().BeTrue();

    private async Task<TriggerRunDispatcher> StartAsync(
        int maxConcurrent, int queueCapacity, int admissionOrderWaitSeconds = 30)
    {
        var dispatcher = new TriggerRunDispatcher(
            Options.Create(new TriggerRunOptions
            {
                MaxConcurrent = maxConcurrent,
                QueueCapacity = queueCapacity,
                AdmissionOrderWaitSeconds = admissionOrderWaitSeconds,
            }),
            new DomainMetrics(_meters),
            NullLogger<TriggerRunDispatcher>.Instance,
            _clock);
        _dispatchers.Add(dispatcher);
        await dispatcher.StartAsync(CancellationToken.None);
        return dispatcher;
    }

    public async ValueTask DisposeAsync()
    {
        _blockNotification.TrySetResult();
        foreach (var dispatcher in _dispatchers)
        {
            await dispatcher.StopAsync(CancellationToken.None);
            dispatcher.Dispose();
        }

        _meters.Dispose();
    }

    private sealed class RecordingFire
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _admissionDecided;

        public Task Started => _started.Task;

        public bool SawCancellation { get; private set; }

        public void Admit() => Volatile.Read(ref _admissionDecided)?.Invoke();

        public void Release() => _release.TrySetResult();

        public async Task RunAsync(Action admissionDecided, CancellationToken cancellationToken)
        {
            Volatile.Write(ref _admissionDecided, admissionDecided);
            _started.TrySetResult();
            try
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                SawCancellation = true;
                throw;
            }
        }
    }

    private sealed class BlockingLookup
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult();

        public Task RunAsync(CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            return _release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class PrivateMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _created = [];

        public IReadOnlyList<Meter> Created => _created;

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _created.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _created)
                meter.Dispose();
        }
    }

    private sealed class DropCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _byReason = [];

        public DropCounter(PrivateMeterFactory meters, string instrumentName = "reeve_trigger_runs_dropped_total")
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == instrumentName && meters.Created.Contains(instrument.Meter))
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var reason = tags.ToArray().FirstOrDefault(tag => tag.Key == "reason").Value?.ToString() ?? "";
                lock (_byReason) _byReason[reason] = _byReason.GetValueOrDefault(reason) + value;
            });
            _listener.Start();
        }

        public long For(string reason)
        {
            lock (_byReason) return _byReason.GetValueOrDefault(reason);
        }

        public void Dispose() => _listener.Dispose();
    }
}
