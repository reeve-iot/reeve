#pragma warning disable CA1861 // Avoid constant arrays as arguments
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class CoalescerSerialisationTests
{
    [Fact]
    public async Task Coalescer_serialises_flush_callbacks_under_20x100_stress()
    {
        var helperId = Guid.NewGuid();
        long appliedTotal = 0;

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            var snapshot = Interlocked.Read(ref appliedTotal);
            return AsyncApply(snapshot, delta);
        }

        async Task AsyncApply(long snapshot, long delta)
        {
            await Task.Yield();
            await Task.Yield();
            var updated = snapshot + delta;
            Interlocked.Exchange(ref appliedTotal, updated);
        }

        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        const int outerIterations = 20;
        const int innerConcurrency = 100;
        const int expectedTotal = outerIterations * innerConcurrency;

        for (int outer = 0; outer < outerIterations; outer++)
        {
            var tasks = new Task[innerConcurrency];
            for (int inner = 0; inner < innerConcurrency; inner++)
                tasks[inner] = coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);
            await Task.WhenAll(tasks);
            await coalescer.FlushAllAsync();
        }

        await coalescer.FlushAllAsync();

        Interlocked.Read(ref appliedTotal).Should().Be(
            expectedTotal,
            "the per-slot semaphore must serialise concurrent _flush callbacks against the same helperId so no read-modify-write window loses an increment");
    }

    [Fact]
    public async Task EnqueueAsync_does_not_block_while_a_flush_is_in_progress()
    {
        var helperId = Guid.NewGuid();
        var flushEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            flushEntered.TrySetResult();
            return releaseFlush.Task;
        }

        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        await coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);
        var flushTask = coalescer.FlushAllAsync();
        await flushEntered.Task;

        const int n = 5000;
        var tasks = new Task[n];
        for (int i = 0; i < n; i++)
            tasks[i] = coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

        releaseFlush.TrySetResult();
        await flushTask;
    }

    [Fact]
    public async Task Slow_flush_on_one_helper_does_not_block_flush_on_another()
    {
        var helperA = Guid.NewGuid();
        var helperB = Guid.NewGuid();
        var aEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bApplied = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            if (id == helperA)
            {
                aEntered.TrySetResult();
                return releaseA.Task;
            }

            bApplied.TrySetResult(delta);
            return Task.CompletedTask;
        }

        var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);
        Task? aFlush = null;
        Task? bFlush = null;
        try
        {
            await coalescer.EnqueueAsync(helperA, 5, CancellationToken.None);
            aFlush = coalescer.FlushAllAsync();
            await aEntered.Task;

            await coalescer.EnqueueAsync(helperB, 7, CancellationToken.None);
            bFlush = coalescer.FlushAllAsync();

            var winner = await Task.WhenAny(bApplied.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            winner.Should().BeSameAs(
                bApplied.Task,
                "helperB's flush callback must run and complete even while helperA's flush is suspended — the per-slot semaphore must not be shared between helpers");

            (await bApplied.Task).Should().Be(7);
        }
        finally
        {
            releaseA.TrySetResult();
            if (aFlush is not null) await aFlush;
            if (bFlush is not null) await bFlush;
            await coalescer.DisposeAsync();
        }
    }

    [Fact]
    public async Task Dispose_releases_per_slot_semaphores_and_is_idempotent()
    {
        var helperId = Guid.NewGuid();
        int flushCount = 0;

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            Interlocked.Increment(ref flushCount);
            return Task.CompletedTask;
        }

        var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        await coalescer.EnqueueAsync(helperId, 3, CancellationToken.None);

        await coalescer.DisposeAsync();
        flushCount.Should().Be(1, "DisposeAsync must drain pending increments before disposing slot resources");

        Func<Task> secondDispose = async () => await coalescer.DisposeAsync();
        await secondDispose.Should().NotThrowAsync("DisposeAsync should be idempotent");

        Func<Task> enqueueAfterDispose = async () => await coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);
        await enqueueAfterDispose.Should()
            .ThrowAsync<ObjectDisposedException>()
            .Where(ex => ex.ObjectName == typeof(HelperCoalescer).FullName,
                "the coalescer should reject post-dispose enqueues via its OWN ObjectDisposedException, not bleed through an inner SemaphoreSlim disposal");
    }

    [Fact]
    public async Task Sequential_FlushAllAsync_calls_observe_distinct_delta_windows()
    {
        var helperId = Guid.NewGuid();
        var deltas = new List<long>();
        var sync = new object();

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            lock (sync) deltas.Add(delta);
            return Task.CompletedTask;
        }

        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        await coalescer.EnqueueAsync(helperId, 10, CancellationToken.None);
        await coalescer.FlushAllAsync();

        await coalescer.EnqueueAsync(helperId, 7, CancellationToken.None);
        await coalescer.FlushAllAsync();

        deltas.Should().Equal(new long[] { 10, 7 },
            "after slot rotation, the next flush window must start from zero");
    }
}
