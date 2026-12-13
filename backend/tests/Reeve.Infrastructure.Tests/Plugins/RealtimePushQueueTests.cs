using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class RealtimePushQueueTests
{
    [Fact]
    public async Task Pushes_run_one_at_a_time_in_the_order_they_were_queued_and_a_slow_one_only_holds_the_ones_behind_it()
    {
        var sent = new ConcurrentQueue<int>();
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = Queue(16);

        queue.Enqueue(async _ => { sent.Enqueue(1); await slow.Task; }, 1);
        queue.Enqueue(_ => { sent.Enqueue(2); return Task.CompletedTask; }, 1);
        queue.Enqueue(_ => { sent.Enqueue(3); return Task.CompletedTask; }, 1);
        await Spin.UntilAsync(() => sent.Count == 1);

        queue.Pending.Should().Be(3);
        sent.Should().Equal(1);

        slow.SetResult();
        await Spin.UntilAsync(() => queue.Pending == 0);
        sent.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task A_full_queue_drops_its_oldest_push_reports_each_drop_and_still_sends_the_newest()
    {
        var sent = new ConcurrentQueue<int>();
        var drops = 0;
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = Queue(2, dropped: _ => Interlocked.Increment(ref drops));

        queue.Enqueue(async _ => { sent.Enqueue(0); await blocker.Task; }, 1);
        await Spin.UntilAsync(() => sent.Count == 1);
        for (var push = 1; push <= 4; push++)
        {
            var value = push;
            queue.Enqueue(_ => { sent.Enqueue(value); return Task.CompletedTask; }, 1);
        }

        Volatile.Read(ref drops).Should().Be(2);
        queue.Pending.Should().Be(3);

        blocker.SetResult();
        await Spin.UntilAsync(() => queue.Pending == 0);
        sent.Should().Equal(0, 3, 4);
    }

    [Fact]
    public async Task A_failing_push_is_counted_and_the_next_push_is_still_sent()
    {
        var sent = new ConcurrentQueue<int>();
        await using var queue = Queue(16);

        queue.Enqueue(_ => throw new TimeoutException(), 1);
        queue.Enqueue(_ => Task.FromException(new InvalidOperationException()), 1);
        queue.Enqueue(_ => { sent.Enqueue(1); return Task.CompletedTask; }, 1);
        await Spin.UntilAsync(() => queue.Pending == 0);

        queue.Failures.Should().Be(2);
        sent.Should().Equal(1);
    }

    [Fact]
    public async Task Disposing_cancels_the_running_push_and_drops_what_is_still_queued()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = 0;
        var queue = Queue(16);
        queue.Enqueue(async token => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); }, 1);
        queue.Enqueue(_ => { Interlocked.Increment(ref later); return Task.CompletedTask; }, 1);
        await started.Task;

        await queue.DisposeAsync();

        queue.Pending.Should().Be(0);
        Volatile.Read(ref later).Should().Be(0);
    }

    [Fact]
    public async Task Queued_bytes_over_the_budget_drop_the_oldest_pushes_and_a_push_larger_than_the_budget_is_refused()
    {
        var sent = new ConcurrentQueue<int>();
        var drops = new ConcurrentQueue<string>();
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processBudget = new DeviceIngestQueueBudget();
        await using var queue = Queue(100, byteBudget: 100, processBudget: processBudget, dropped: drops.Enqueue);

        queue.Enqueue(async _ => { sent.Enqueue(0); await blocker.Task; }, 10);
        await Spin.UntilAsync(() => sent.Count == 1);
        for (var push = 1; push <= 4; push++)
        {
            var value = push;
            queue.Enqueue(_ => { sent.Enqueue(value); return Task.CompletedTask; }, 40);
        }
        queue.Enqueue(_ => { sent.Enqueue(99); return Task.CompletedTask; }, 101);

        queue.QueuedBytes.Should().Be(80);
        processBudget.ReservedBytes.Should().Be(80);
        drops.Should().Equal("evicted", "evicted", "oversized");

        blocker.SetResult();
        await Spin.UntilAsync(() => queue.Pending == 0);
        sent.Should().Equal(0, 3, 4);
        processBudget.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_push_the_shared_process_budget_cannot_hold_evicts_this_queues_oldest_and_is_dropped_when_nothing_is_left()
    {
        var sent = new ConcurrentQueue<int>();
        var drops = new ConcurrentQueue<string>();
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processBudget = new DeviceIngestQueueBudget();
        processBudget.TryReserve(60, 100).Should().BeTrue();
        await using var queue = Queue(100, byteBudget: 1000, processBudget: processBudget, processByteBudget: 100, dropped: drops.Enqueue);

        queue.Enqueue(async _ => { sent.Enqueue(0); await blocker.Task; }, 1);
        await Spin.UntilAsync(() => sent.Count == 1);
        queue.Enqueue(_ => { sent.Enqueue(1); return Task.CompletedTask; }, 30);
        queue.Enqueue(_ => { sent.Enqueue(2); return Task.CompletedTask; }, 30);
        queue.Enqueue(_ => { sent.Enqueue(3); return Task.CompletedTask; }, 50);

        drops.Should().Equal("evicted", "budget");
        processBudget.ReservedBytes.Should().Be(90);

        blocker.SetResult();
        await Spin.UntilAsync(() => queue.Pending == 0);
        sent.Should().Equal(0, 2);
    }

    [Fact]
    public async Task A_queue_built_inside_a_scope_drains_its_pushes_outside_that_scope()
    {
        var scopes = new AmbientClusterScopes();
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RealtimePushQueue queue;
        using (scopes.BeginUnitOfWork())
        {
            queue = Queue(4);
        }

        await using (queue)
        {
            queue.Enqueue(_ =>
            {
                observed.TrySetResult(scopes.Current is not null);
                return Task.CompletedTask;
            }, 1);

            (await observed.Task.WaitAsync(TimeSpan.FromSeconds(20))).Should().BeFalse();
        }
    }

    private static RealtimePushQueue Queue(
        int capacity,
        long byteBudget = long.MaxValue,
        DeviceIngestQueueBudget? processBudget = null,
        long processByteBudget = long.MaxValue,
        Action<string>? dropped = null) =>
        new(capacity, byteBudget, processBudget ?? new DeviceIngestQueueBudget(), processByteBudget,
            dropped ?? (_ => { }), NullLogger.Instance, Guid.NewGuid());
}
