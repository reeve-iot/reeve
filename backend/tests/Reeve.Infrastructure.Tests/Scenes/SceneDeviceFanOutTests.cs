using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Infrastructure.Scenes;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneDeviceFanOutTests : IDisposable
{
    private readonly CancellationTokenSource guard = new(TimeSpan.FromSeconds(10));

    public void Dispose() => guard.Dispose();

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task every_item_is_in_flight_at_once_within_the_bound()
    {
        var allIn = NewGate();
        var entered = 0;

        var results = await SceneDeviceFanOut.RunAsync(
            new[] { "a", "b", "c" }, 8,
            async (item, ct) =>
            {
                if (Interlocked.Increment(ref entered) == 3)
                {
                    allIn.TrySetResult();
                }

                await allIn.Task.WaitAsync(ct);
                return item;
            },
            guard.Token);

        results.Should().Equal("a", "b", "c");
    }

    [Fact]
    public async Task no_more_than_the_bound_start()
    {
        var gates = Enumerable.Range(0, 5).Select(_ => NewGate()).ToArray();
        var running = 0;
        var maxRunning = 0;

        var run = SceneDeviceFanOut.RunAsync(
            Enumerable.Range(0, 5).ToList(), 2,
            async (item, ct) =>
            {
                var now = Interlocked.Increment(ref running);
                int seen;
                while (now > (seen = Volatile.Read(ref maxRunning)) && Interlocked.CompareExchange(ref maxRunning, now, seen) != seen)
                {
                }

                await gates[item].Task.WaitAsync(ct);
                Interlocked.Decrement(ref running);
                return item;
            },
            guard.Token);

        foreach (var gate in gates)
        {
            gate.TrySetResult();
        }

        var results = await run;

        results.Should().Equal(0, 1, 2, 3, 4);
        maxRunning.Should().Be(2);
    }

    [Fact]
    public async Task a_throwing_branch_cancels_running_siblings_and_surfaces_unwrapped()
    {
        var bothIn = NewGate();
        var inside = 0;
        var cancelled = new ConcurrentBag<string>();

        async Task<int> Sibling(string name, CancellationToken ct)
        {
            if (Interlocked.Increment(ref inside) == 2)
            {
                bothIn.TrySetResult();
            }

            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.Add(name);
                throw;
            }

            return 0;
        }

        var act = () => SceneDeviceFanOut.RunAsync(
            new[] { "a", "b", "c" }, 8,
            async (item, ct) =>
            {
                if (item != "a")
                {
                    return await Sibling(item, ct);
                }

                await bothIn.Task.WaitAsync(ct);
                throw new InvalidOperationException("boom");
            },
            guard.Token);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("boom");
        cancelled.Should().BeEquivalentTo(["b", "c"]);
    }

    [Fact]
    public async Task items_waiting_for_a_slot_never_start_after_a_throw()
    {
        var aMayThrow = NewGate();
        var started = new ConcurrentBag<string>();

        var run = SceneDeviceFanOut.RunAsync<string, int>(
            new[] { "a", "b", "c" }, 1,
            async (item, ct) =>
            {
                started.Add(item);
                await aMayThrow.Task.WaitAsync(ct);
                throw new InvalidOperationException("boom");
            },
            guard.Token);

        aMayThrow.SetResult();

        await run.Awaiting(r => r).Should().ThrowExactlyAsync<InvalidOperationException>();
        started.Should().BeEquivalentTo(["a"]);
    }

    [Fact]
    public async Task caller_cancellation_surfaces_as_OperationCanceledException()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var allIn = NewGate();
        var entered = 0;
        var sawCancellation = new ConcurrentBag<int>();

        var run = SceneDeviceFanOut.RunAsync(
            new[] { 1, 2, 3 }, 8,
            async (item, ct) =>
            {
                if (Interlocked.Increment(ref entered) == 3)
                {
                    allIn.TrySetResult();
                }

                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    sawCancellation.Add(item);
                    throw;
                }

                return item;
            },
            caller.Token);

        await allIn.Task.WaitAsync(guard.Token);
        caller.Cancel();

        Exception? surfaced = null;
        try
        {
            await run;
        }
        catch (Exception ex)
        {
            surfaced = ex;
        }

        surfaced.Should().BeAssignableTo<OperationCanceledException>();
        sawCancellation.Should().BeEquivalentTo([1, 2, 3]);
    }

    [Fact]
    public async Task results_are_in_item_order_not_completion_order()
    {
        var bDone = NewGate();
        var cDone = NewGate();

        var results = await SceneDeviceFanOut.RunAsync(
            new[] { "a", "b", "c" }, 8,
            async (item, ct) =>
            {
                switch (item)
                {
                    case "a":
                        await Task.WhenAll(bDone.Task, cDone.Task).WaitAsync(ct);
                        break;
                    case "b":
                        bDone.TrySetResult();
                        break;
                    default:
                        cDone.TrySetResult();
                        break;
                }

                return item;
            },
            guard.Token);

        results.Should().Equal("a", "b", "c");
    }

    [Fact]
    public async Task the_call_ends_only_after_every_sibling_has_unwound()
    {
        var bothIn = NewGate();
        var inside = 0;
        var bSawCancel = NewGate();
        var cSawCancel = NewGate();
        var cGate = NewGate();

        var run = SceneDeviceFanOut.RunAsync(
            new[] { "a", "b", "c" }, 8,
            async (item, ct) =>
            {
                if (item == "a")
                {
                    await bothIn.Task.WaitAsync(ct);
                    throw new InvalidOperationException("boom");
                }

                if (Interlocked.Increment(ref inside) == 2)
                {
                    bothIn.TrySetResult();
                }

                if (item == "b")
                {
                    ct.Register(() => bSawCancel.TrySetResult());
                    await Task.Delay(Timeout.Infinite, ct);
                }
                else
                {
                    ct.Register(() => cSawCancel.TrySetResult());
                    await cGate.Task;
                }

                return item;
            },
            guard.Token);

        await Task.WhenAll(bSawCancel.Task, cSawCancel.Task).WaitAsync(guard.Token);

        run.IsCompleted.Should().BeFalse();

        cGate.SetResult();

        await run.Awaiting(r => r).Should().ThrowExactlyAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task the_original_exception_wins_when_a_sibling_unwinds_inline_during_the_abort()
    {
        var bRegistered = NewGate();

        var act = () => Task.Run(() => SceneDeviceFanOut.RunAsync(
            new[] { "a", "b" }, 8,
            async (item, ct) =>
            {
                if (item == "a")
                {
                    await bRegistered.Task.WaitAsync(ct);
                    throw new InvalidOperationException("boom");
                }

                var inline = new TaskCompletionSource<int>();
                ct.Register(() => inline.TrySetCanceled(ct));
                bRegistered.TrySetResult();
                return await inline.Task;
            },
            guard.Token));

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("boom");
    }
}
