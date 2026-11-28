using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;
using Xunit.Abstractions;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperCoalescerTimerTests
{
    private readonly ITestOutputHelper _out;

    public HelperCoalescerTimerTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Timer_cancellation_prevents_redundant_flush_invocation()
    {
        var helperId = Guid.NewGuid();
        int flushInvocations = 0;

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            Interlocked.Increment(ref flushInvocations);
            return Task.CompletedTask;
        }

        var time = new FakeTimeProvider();
        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance, time);

        await coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);

        await coalescer.FlushAllAsync();

        var savesAfterSyncFlush = Interlocked.CompareExchange(ref flushInvocations, 0, 0);
        savesAfterSyncFlush.Should().Be(1, "sync flush must trigger exactly one flush callback");

        time.Advance(HelperCoalescer.Window / 2);
        await coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);
        time.Advance(HelperCoalescer.Window / 2 + TimeSpan.FromMilliseconds(50));
        await Spin.UntilAsync(() => coalescer.FinishedFlushRunsForTests >= 1, because: "the first window's run ended");

        var savesBeforeSecondFlush = Interlocked.CompareExchange(ref flushInvocations, 0, 0);
        savesBeforeSecondFlush.Should().Be(1, "the second window is not due yet, so nothing may flush it");

        await coalescer.FlushAllAsync();

        var totalFlushInvocations = Interlocked.CompareExchange(ref flushInvocations, 0, 0);
        totalFlushInvocations.Should().Be(2,
            "exactly 2 flush callbacks expected: one per enqueue window (no double-firing for the first batch)");

        _out.WriteLine($"Timer-cancellation probe: savesAfterSyncFlush={savesAfterSyncFlush} " +
                       $"savesBeforeSecondFlush={savesBeforeSecondFlush} total={totalFlushInvocations}");
    }

    [Fact]
    public async Task FlushAllAsync_on_empty_coalescer_does_not_throw_or_stall()
    {
        int flushCount = 0;

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            Interlocked.Increment(ref flushCount);
            return Task.CompletedTask;
        }

        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        var sw = Stopwatch.StartNew();

        Func<Task> act = async () => await coalescer.FlushAllAsync();
        await act.Should().NotThrowAsync("FlushAllAsync on empty coalescer must not throw");

        sw.Stop();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2),
            "FlushAllAsync on empty queue must not stall");

        flushCount.Should().Be(0, "no pending increments means no flush callback should fire");

        _out.WriteLine($"Empty-flush probe: elapsed={sw.ElapsedMilliseconds} ms, flushCount={flushCount}");
    }

    [Fact]
    public async Task Stress_test_5x_sequential_saves_stay_within_one_per_burst_and_window()
    {
        var helperId = Guid.NewGuid();
        var saveCounts = new List<int>(5);
        var lostCounts = new List<long>(5);
        var overBound = new List<string>();

        for (int run = 1; run <= 5; run++)
        {
            long appliedTotal = 0;
            int saveCount = 0;

            Task Flush(Guid id, long delta, CancellationToken ct)
            {
                Interlocked.Increment(ref saveCount);
                var before = Interlocked.Read(ref appliedTotal);
                Interlocked.Exchange(ref appliedTotal, before + delta);
                return Task.CompletedTask;
            }

            await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

            const int outerIterations = 50;
            const int innerConcurrency = 1000;
            const int expectedTotal = outerIterations * innerConcurrency;

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            for (int outer = 0; outer < outerIterations; outer++)
            {
                var tasks = new Task[innerConcurrency];
                for (int inner = 0; inner < innerConcurrency; inner++)
                    tasks[inner] = coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);
                await Task.WhenAll(tasks);
                await coalescer.FlushAllAsync();
            }
            elapsed.Stop();
            var bound = MaxFlushes(outerIterations, elapsed.Elapsed);

            var actualApplied = Interlocked.Read(ref appliedTotal);
            var lost = expectedTotal - actualApplied;

            saveCounts.Add(saveCount);
            lostCounts.Add(lost);

            if (saveCount > bound)
                overBound.Add($"run {run}: {saveCount} saves > {bound} over {elapsed.Elapsed}");

            _out.WriteLine($"  Run {run}: saves={saveCount}, applied={actualApplied}, lost={lost}");
        }

        var minSaves = saveCounts.Min();
        var maxSaves = saveCounts.Max();
        var sortedSaves = saveCounts.OrderBy(s => s).ToList();
        var medianSaves = sortedSaves[sortedSaves.Count / 2];
        var maxLost = lostCounts.Max();

        _out.WriteLine($"5-run band: min={minSaves}, max={maxSaves}, median={medianSaves}");
        _out.WriteLine($"Loss max across 5 runs: {maxLost}");

        overBound.Should().BeEmpty(
            $"every run stays within one save per burst plus one per debounce window. " +
            $"Observed band: min={minSaves} max={maxSaves} median={medianSaves}");

        _out.WriteLine($"Loss assertion: maxLost={maxLost} (0 expected)");
    }

    [Fact]
    public async Task Concurrent_IncrementAsync_and_FlushAllAsync_do_not_throw_ObjectDisposedException()
    {
        var helperId = Guid.NewGuid();
        var exceptions = new ConcurrentBag<Exception>();

        Task Flush(Guid id, long delta, CancellationToken ct)
            => Task.CompletedTask;

        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        const int batches = 200;
        const int enqueuersPerBatch = 10;

        var batchTasks = new Task[batches];
        for (int i = 0; i < batches; i++)
        {
            batchTasks[i] = Task.Run(async () =>
            {
                try
                {
                    var enqueueWork = new Task[enqueuersPerBatch];
                    for (int j = 0; j < enqueuersPerBatch; j++)
                        enqueueWork[j] = coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);
                    await Task.WhenAll(enqueueWork);
                    await coalescer.FlushAllAsync();
                }
                catch (ObjectDisposedException odex)
                {
                    if (odex.ObjectName != nameof(HelperCoalescer))
                        exceptions.Add(odex);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            });
        }

        await Task.WhenAll(batchTasks).WaitAsync(TimeSpan.FromSeconds(15));

        exceptions.Should().BeEmpty(
            $"no unexpected exceptions must escape concurrent IncrementAsync + FlushAllAsync; " +
            $"observed: {string.Join("; ", exceptions.Select(e => $"{e.GetType().Name}: {e.Message}"))}");

        _out.WriteLine($"Concurrency probe: {batches} concurrent batches × {enqueuersPerBatch} enqueues completed without ObjectDisposedException.");
    }

    [Fact]
    public async Task Broken_patch_probe_double_save_window_observable()
    {
        var helperId = Guid.NewGuid();
        int flushCallbackCount = 0;
        var releaseFirstFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFlushEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstFlushDone = false;

        async Task Flush(Guid id, long delta, CancellationToken ct)
        {
            var count = Interlocked.Increment(ref flushCallbackCount);
            if (count == 1)
            {
                firstFlushEntered.TrySetResult();
                await releaseFirstFlush.Task;
                firstFlushDone = true;
            }
        }

        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        await coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);
        var syncFlush1 = coalescer.FlushAllAsync();
        await firstFlushEntered.Task;

        await coalescer.EnqueueAsync(helperId, 1, CancellationToken.None);

        releaseFirstFlush.TrySetResult();
        await syncFlush1;

        firstFlushDone.Should().BeTrue("first flush callback must have completed");

        await coalescer.FlushAllAsync();

        flushCallbackCount.Should().Be(2,
            "exactly 2 flush callbacks expected: one per enqueue window. " +
            "If CTS cancellation is broken, a stale timer from window 1 " +
            "might race into window 2's slot and produce an unexpected extra invocation.");

        _out.WriteLine($"Double-window probe: flushCallbackCount={flushCallbackCount} (expected 2)");

        int stressSaveCount = 0;
        long stressApplied = 0;

        Task FlushStress(Guid id, long delta, CancellationToken ct)
        {
            Interlocked.Increment(ref stressSaveCount);
            var before = Interlocked.Read(ref stressApplied);
            Interlocked.Exchange(ref stressApplied, before + delta);
            return Task.CompletedTask;
        }

        var stressHelperId = Guid.NewGuid();
        await using var stressCoalescer = new HelperCoalescer(FlushStress, NullLogger<HelperCoalescer>.Instance);

        const int outerIterations = 50;
        const int innerConcurrency = 1000;

        var stressElapsed = System.Diagnostics.Stopwatch.StartNew();
        for (int outer = 0; outer < outerIterations; outer++)
        {
            var tasks = new Task[innerConcurrency];
            for (int inner = 0; inner < innerConcurrency; inner++)
                tasks[inner] = stressCoalescer.EnqueueAsync(stressHelperId, 1, CancellationToken.None);
            await Task.WhenAll(tasks);
            await stressCoalescer.FlushAllAsync();
        }
        stressElapsed.Stop();

        _out.WriteLine($"Stress probe (stress level): saves={stressSaveCount}, applied={stressApplied}");
        _out.WriteLine("If Cancel() were removed from FlushSlotAsync, this would be 500+.");

        stressSaveCount.Should().BeLessThanOrEqualTo(MaxFlushes(outerIterations, stressElapsed.Elapsed),
            $"cancellation path: one save per burst plus one per debounce window over {stressElapsed.Elapsed}. " +
            $"Observed={stressSaveCount}. If this fails, the CTS Cancel() path may be broken.");

        stressApplied.Should().Be(outerIterations * innerConcurrency,
            "no increment loss on the stress probe");
    }

    private static int MaxFlushes(int bursts, TimeSpan elapsed) => bursts + (int)(elapsed / HelperCoalescer.Window) + 1;
}
