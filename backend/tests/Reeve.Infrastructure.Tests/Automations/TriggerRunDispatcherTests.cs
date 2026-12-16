using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerRunDispatcherTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly PrivateMeterFactory _meters = new();
    private readonly List<TriggerRunDispatcher> _dispatchers = [];

    [Fact]
    public async Task Runs_up_to_max_concurrent_items_at_once()
    {
        var dispatcher = await StartAsync(maxConcurrent: 2, queueCapacity: 10);
        var items = Enumerable.Range(0, 3).Select(_ => new BlockingItem()).ToList();

        foreach (var item in items)
            dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), item.RunAsync).Should().BeTrue();

        await items[0].Started.WaitAsync(Patience);
        await items[1].Started.WaitAsync(Patience);
        dispatcher.QueuedRuns.Should().Be(1, "both workers are busy, so the third item is still waiting in the lane");
        items[2].Started.IsCompleted.Should().BeFalse("both workers are busy");

        items[0].Release();
        await items[2].Started.WaitAsync(Patience);
    }

    [Fact]
    public async Task Work_for_a_free_worker_is_taken_only_while_a_worker_is_free_to_start_it_now()
    {
        var dispatcher = await StartAsync(maxConcurrent: 2, queueCapacity: 10);
        var first = new BlockingItem();
        var second = new BlockingItem();
        var refused = new BlockingItem();

        dispatcher.TryEnqueueOnFreeWorker(Guid.NewGuid(), Guid.NewGuid(), first.RunAsync).Should().BeTrue();
        await first.Started.WaitAsync(Patience);
        dispatcher.TryEnqueueOnFreeWorker(Guid.NewGuid(), Guid.NewGuid(), second.RunAsync).Should().BeTrue();
        await second.Started.WaitAsync(Patience);

        dispatcher.TryEnqueueOnFreeWorker(Guid.NewGuid(), Guid.NewGuid(), refused.RunAsync).Should().BeFalse(
            "both workers are busy, so the work would wait in the lane instead of starting");
        dispatcher.QueuedRuns.Should().Be(0);

        first.Release();
        await Spin.UntilAsync(() => dispatcher.TryEnqueueOnFreeWorker(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask), Patience);
        second.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
        refused.Started.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_full_queue_refuses_the_newest_item_and_counts_it()
    {
        using var drops = new DropCounter(_meters);
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 1);
        var running = new BlockingItem();
        var queued = new BlockingItem();
        var refused = new BlockingItem();

        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), running.RunAsync).Should().BeTrue();
        await running.Started.WaitAsync(Patience);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), queued.RunAsync).Should().BeTrue();

        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), refused.RunAsync).Should().BeFalse();
        drops.For(DomainMetrics.TriggerRunDropReason.QueueFull).Should().Be(1);

        running.Release();
        queued.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
        queued.Started.IsCompleted.Should().BeTrue("the item already queued keeps its place");
        refused.Started.IsCompleted.Should().BeFalse("the newest item is the one dropped");
    }

    [Fact]
    public async Task A_fire_notifies_its_waiters_while_every_run_slot_is_busy_and_queues_its_run_afterwards()
    {
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 10);
        var sleeper = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), sleeper.RunAsync);
        await sleeper.Started.WaitAsync(Patience);

        var order = new List<string>();
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.TryEnqueueFire(
            Guid.NewGuid(), Guid.NewGuid(),
            _ =>
            {
                lock (order) order.Add("notify");
                notified.TrySetResult();
                return Task.CompletedTask;
            },
            (_, _) =>
            {
                lock (order) order.Add("run");
                return Task.CompletedTask;
            }).Should().BeTrue();

        await notified.Task.WaitAsync(Patience);
        sleeper.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
        order.Should().Equal("notify", "run");
    }

    [Fact]
    public async Task A_full_notification_queue_refuses_the_newest_fire_and_counts_it()
    {
        using var drops = new DropCounter(_meters);
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 1);
        var slowLookups = Enumerable.Range(0, TriggerRunDispatcher.NotificationWorkers).Select(_ => new BlockingItem()).ToList();
        foreach (var lookup in slowLookups)
        {
            dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), lookup.RunAsync, (_, _) => Task.CompletedTask);
            await lookup.Started.WaitAsync(Patience);
        }

        dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask, (_, _) => Task.CompletedTask)
            .Should().BeTrue("one fire fits in the queue");
        dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask, (_, _) => Task.CompletedTask)
            .Should().BeFalse();

        drops.For(DomainMetrics.TriggerRunDropReason.NotificationQueueFull).Should().Be(1);
        foreach (var lookup in slowLookups) lookup.Release();
    }

    [Fact]
    public async Task A_clustered_fire_with_a_full_run_lane_is_dropped_before_claim_or_notification()
    {
        using var drops = new DropCounter(_meters);
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 1);
        var running = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), running.RunAsync).Should().BeTrue();
        await running.Started.WaitAsync(Patience);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask).Should().BeTrue();

        var claimCount = 0;
        var notified = false;
        dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), _ =>
        {
            Interlocked.Increment(ref claimCount);
            return Task.FromResult(true);
        }, _ =>
        {
            notified = true;
            return Task.CompletedTask;
        }, (_, _) => Task.CompletedTask).Should().BeTrue();

        await drops.WhenAtLeastAsync(DomainMetrics.TriggerRunDropReason.QueueFull, 1).WaitAsync(Patience);
        claimCount.Should().Be(0);
        notified.Should().BeFalse();
        drops.For(DomainMetrics.TriggerRunDropReason.QueueFull).Should().Be(1);
        running.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_single_node_fire_notifies_waiters_before_a_full_run_lane_drops_it()
    {
        using var drops = new DropCounter(_meters);
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 1);
        var running = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), running.RunAsync).Should().BeTrue();
        await running.Started.WaitAsync(Patience);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask).Should().BeTrue();

        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = false;
        dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), _ =>
        {
            notified.TrySetResult();
            return Task.CompletedTask;
        }, (_, _) =>
        {
            ran = true;
            return Task.CompletedTask;
        }).Should().BeTrue();

        await notified.Task.WaitAsync(Patience);
        await drops.WhenAtLeastAsync(DomainMetrics.TriggerRunDropReason.QueueFull, 1).WaitAsync(Patience);
        ran.Should().BeFalse();
        drops.For(DomainMetrics.TriggerRunDropReason.QueueFull).Should().Be(1);
        running.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_clustered_fire_that_loses_run_lane_capacity_after_claim_waits_then_drops()
    {
        using var drops = new DropCounter(_meters);
        var clock = new ParkingClock();
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 1, clock: clock);
        var running = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), running.RunAsync).Should().BeTrue();
        await running.Started.WaitAsync(Patience);

        var claimEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = false;
        var ran = false;
        dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), async _ =>
        {
            claimEntered.TrySetResult();
            await releaseClaim.Task;
            return true;
        }, _ =>
        {
            notified = true;
            return Task.CompletedTask;
        }, (_, _) =>
        {
            ran = true;
            return Task.CompletedTask;
        }).Should().BeTrue();

        await claimEntered.Task.WaitAsync(Patience);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask).Should().BeTrue();
        releaseClaim.TrySetResult();
        await clock.UntilParkedAsync(1);
        var dropped = drops.WhenAtLeastAsync(DomainMetrics.TriggerRunDropReason.QueueFull, 1).WaitAsync(Patience);
        var waited = await clock.AdvanceUntilAsync(dropped, TimeSpan.FromMilliseconds(25));

        waited.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200));
        notified.Should().BeTrue();
        ran.Should().BeFalse();
        drops.For(DomainMetrics.TriggerRunDropReason.QueueFull).Should().Be(1);
        running.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task WhenIdleAsync_completes_only_after_queued_and_running_items_finish()
    {
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 10);
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        var first = new BlockingItem();
        var second = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), first.RunAsync);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), second.RunAsync);

        var idle = dispatcher.WhenIdleAsync(CancellationToken.None);
        first.Release();
        await second.Started.WaitAsync(Patience);
        idle.IsCompleted.Should().BeFalse("the second item is still running");

        second.Release();
        await idle.WaitAsync(Patience);
    }

    [Fact]
    public async Task Stopping_cancels_the_running_item_and_discards_the_queued_ones()
    {
        using var drops = new DropCounter(_meters);
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 10);
        var running = new BlockingItem();
        var queued = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), running.RunAsync);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), queued.RunAsync);
        await running.Started.WaitAsync(Patience);

        await dispatcher.StopAsync(CancellationToken.None).WaitAsync(Patience);

        running.SawCancellation.Should().BeTrue();
        queued.Started.IsCompleted.Should().BeFalse("a stopping host does not start queued runs");
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), new BlockingItem().RunAsync).Should().BeFalse();
        drops.For(DomainMetrics.TriggerRunDropReason.QueueFull).Should().Be(0, "a refusal during shutdown is not queue overflow");
        drops.For(DomainMetrics.TriggerRunDropReason.ShuttingDown).Should().Be(2,
            "the discarded queued run and the refused late fire both never ran, and both are counted");
    }

    [Fact]
    public async Task Stopping_gives_up_on_an_item_that_ignores_cancellation_when_the_shutdown_token_expires()
    {
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 10);
        var stubborn = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ =>
        {
            started.TrySetResult();
            return stubborn.Task;
        });
        await started.Task.WaitAsync(Patience);

        using var shutdownTimeout = new CancellationTokenSource();
        var stop = dispatcher.StopAsync(shutdownTimeout.Token);
        await shutdownTimeout.CancelAsync();

        await stop.WaitAsync(Patience);
        stubborn.TrySetResult();
    }

    [Fact]
    public async Task A_failing_item_does_not_stop_its_worker()
    {
        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 10);
        var next = new BlockingItem();

        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ => throw new InvalidOperationException("boom"));
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ => Task.FromException(new InvalidOperationException("boom")));
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), next.RunAsync);

        await next.Started.WaitAsync(Patience);
        next.Release();
        await dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_run_joins_the_trace_of_the_fire_even_after_the_fire_span_ended()
    {
        using var probe = new ActivitySource($"trigger-run-test-{Guid.NewGuid():N}");
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == probe.Name
                || source.Name == Reeve.Application.Abstractions.WorkflowTelemetryNames.ActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        var dispatcher = await StartAsync(maxConcurrent: 1, queueCapacity: 10);
        var blocker = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), blocker.RunAsync);
        await blocker.Started.WaitAsync(Patience);

        var seen = new TaskCompletionSource<(ActivityTraceId Trace, ActivitySpanId Parent)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ActivityTraceId fireTrace;
        ActivitySpanId fireSpan;
        using (var fire = probe.StartActivity("device.ingest")!)
        {
            fireTrace = fire.TraceId;
            fireSpan = fire.SpanId;
            dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ =>
            {
                seen.TrySetResult(Activity.Current is { } current ? (current.TraceId, current.ParentSpanId) : null);
                return Task.CompletedTask;
            });
        }

        blocker.Release();
        var run = await seen.Task.WaitAsync(Patience);

        run.Should().NotBeNull("the run must execute inside a span");
        run!.Value.Trace.Should().Be(fireTrace, "a run must stay in the trace of the fire that caused it");
        run.Value.Parent.Should().Be(fireSpan);
    }

    private async Task<TriggerRunDispatcher> StartAsync(
        int maxConcurrent, int queueCapacity, int admissionOrderWaitSeconds = 30, TimeProvider? clock = null)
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
            clock);
        _dispatchers.Add(dispatcher);
        await dispatcher.StartAsync(CancellationToken.None);
        return dispatcher;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var dispatcher in _dispatchers)
        {
            await dispatcher.StopAsync(CancellationToken.None);
            dispatcher.Dispose();
        }

        _meters.Dispose();
    }

    [Fact]
    public async Task A_single_node_fire_with_full_run_lane_does_not_log_claimed_fire_warning()
    {
        var logger = new CapturingLogger<TriggerRunDispatcher>();
        var dispatcher = new TriggerRunDispatcher(
            Options.Create(new TriggerRunOptions
            {
                MaxConcurrent = 1,
                QueueCapacity = 1,
                AdmissionOrderWaitSeconds = 30,
            }),
            new DomainMetrics(_meters),
            logger);
        _dispatchers.Add(dispatcher);
        await dispatcher.StartAsync(CancellationToken.None);
        var running = new BlockingItem();
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), running.RunAsync).Should().BeTrue();
        await running.Started.WaitAsync(Patience);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ => Task.CompletedTask).Should().BeTrue();

        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = false;
        dispatcher.TryEnqueueFire(Guid.NewGuid(), Guid.NewGuid(), _ =>
        {
            notified.TrySetResult();
            return Task.CompletedTask;
        }, (_, _) =>
        {
            ran = true;
            return Task.CompletedTask;
        }).Should().BeTrue();

        await notified.Task.WaitAsync(Patience);
        await logger.Logged.Task.WaitAsync(Patience);
        var claimedFireWarnings = logger.Logs
            .Where(l => l.Level == LogLevel.Warning && l.Message.Contains("claimed a fire but the run lane rejected it"))
            .ToList();
        claimedFireWarnings.Should().BeEmpty("single-node fire should not log claimed-fire warning");
        ran.Should().BeFalse();
        running.Release();
        await dispatcher.StopAsync(CancellationToken.None);
        dispatcher.Dispose();
    }

    [Fact]
    public async Task StopAsync_after_dispose_completes_without_throwing()
    {
        var options = Options.Create(new TriggerRunOptions());
        var metrics = new DomainMetrics(new PrivateMeterFactory());
        var dispatcher = new TriggerRunDispatcher(options, metrics, NullLogger<TriggerRunDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        dispatcher.Dispose();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Concurrent_stops_both_complete_and_dispose_follows()
    {
        var options = Options.Create(new TriggerRunOptions());
        var metrics = new DomainMetrics(new PrivateMeterFactory());
        var dispatcher = new TriggerRunDispatcher(options, metrics, NullLogger<TriggerRunDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await Task.WhenAll(dispatcher.StopAsync(CancellationToken.None), dispatcher.StopAsync(CancellationToken.None));

        dispatcher.Dispose();
        await dispatcher.StopAsync(CancellationToken.None);
    }

    private sealed class BlockingItem
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public bool SawCancellation { get; private set; }

        public void Release() => _release.TrySetResult();

        public async Task RunAsync(CancellationToken cancellationToken)
        {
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

        public DropCounter(PrivateMeterFactory meters)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "reeve_trigger_runs_dropped_total" && meters.Created.Contains(instrument.Meter))
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var reason = "";
                foreach (var tag in tags)
                {
                    if (tag.Key == "reason") reason = tag.Value as string ?? "";
                }

                lock (_byReason) _byReason[reason] = _byReason.GetValueOrDefault(reason) + value;
            });
            _listener.Start();
        }

        public long For(string reason)
        {
            lock (_byReason) return _byReason.GetValueOrDefault(reason);
        }

        public Task WhenAtLeastAsync(string reason, long count) => Spin.UntilAsync(() => For(reason) >= count);

        public void Dispose() => _listener.Dispose();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _logs = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Logs => _logs.ToArray();

        public TaskCompletionSource Logged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _logs.Enqueue((logLevel, formatter(state, exception)));
            Logged.TrySetResult();
        }
    }

}
