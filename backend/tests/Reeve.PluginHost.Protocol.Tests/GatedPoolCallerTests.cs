using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class GatedPoolCallerTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task No_more_than_the_limit_of_calls_are_outstanding()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(3);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 2);

        var calls = Enumerable.Range(1, 3).Select(number => Call(caller, number)).ToList();
        await peer.Entered(1).WaitAsync(HangGuard);
        await peer.Entered(2).WaitAsync(HangGuard);

        peer.Seen.Should().BeEquivalentTo([1, 2]);
        calls[2].IsCompleted.Should().BeFalse();
        peer.Release(1);
        await peer.Entered(3).WaitAsync(HangGuard);
        peer.Release(2);
        peer.Release(3);
        await Task.WhenAll(calls).WaitAsync(HangGuard);
        peer.MaxConcurrent.Should().Be(2);
    }

    [Fact]
    public async Task Calls_started_in_order_reach_a_lane_in_order_while_others_wait()
    {
        const int Calls = 200;
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(Calls);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 3);

        var calls = Enumerable.Range(1, Calls).Select(number => Call(caller, number, new PoolCallOptions(Lane: "ordered"))).ToList();
        for (var number = 1; number <= Calls; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
        peer.Seen.Should().Equal(Enumerable.Range(1, Calls));
    }

    [Fact]
    public async Task A_call_is_not_held_up_by_the_serialisation_of_another_call_being_started()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(3);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = BlockingGreetings(entered, release);

        var first = Call(caller, 1);
        await peer.Entered(1).WaitAsync(HangGuard);
        var second = caller.CallAsync("gated", new Greeting("2"), blocking, SessionTestJson.Default.Greeting, new PoolCallOptions(), CancellationToken.None);
        peer.Release(1);
        await entered.Task.WaitAsync(HangGuard);
        Task<Greeting> third;
        try
        {
            third = await Task.Factory.StartNew(() => Call(caller, 3)).WaitAsync(HangGuard);
        }
        finally
        {
            release.TrySetResult();
        }

        await peer.Entered(2).WaitAsync(HangGuard);
        peer.Release(2);
        await peer.Entered(3).WaitAsync(HangGuard);
        peer.Release(3);

        await Task.WhenAll(first, second, third).WaitAsync(HangGuard);
        peer.Seen.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task A_waiting_call_is_cancelled_by_its_token_without_being_sent()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(3);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);
        using var cancellation = new CancellationTokenSource();

        var first = Call(caller, 1);
        await peer.Entered(1).WaitAsync(HangGuard);
        var waiting = Call(caller, 2, cancellation.Token);
        await cancellation.CancelAsync();
        await waiting.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        peer.Release(1);
        await first.WaitAsync(HangGuard);
        var third = Call(caller, 3);
        await peer.Entered(3).WaitAsync(HangGuard);
        peer.Release(3);
        await third.WaitAsync(HangGuard);

        peer.Seen.Should().Equal(1, 3);
    }

    [Fact]
    public async Task A_call_still_queued_at_its_deadline_fails_as_a_missed_deadline()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);
        var deadline = TimeSpan.FromSeconds(5);

        var first = Call(caller, 1);
        await peer.Entered(1).WaitAsync(HangGuard);
        var waiting = Call(caller, 2, new PoolCallOptions(deadline));
        caller.Queued.Should().Be(1);
        pair.TimeA.Advance(deadline);

        var failure = await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        caller.Queued.Should().Be(0);
        peer.Release(1);
        await first.WaitAsync(HangGuard);
        peer.Seen.Should().Equal(1);
    }

    [Fact]
    public async Task A_call_that_starts_after_waiting_gets_the_remaining_deadline()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);

        var first = Call(caller, 1);
        await peer.Entered(1).WaitAsync(HangGuard);
        var second = Call(caller, 2, new PoolCallOptions(TimeSpan.FromSeconds(10)));
        pair.TimeA.Advance(TimeSpan.FromSeconds(4));
        peer.Release(1);
        await first.WaitAsync(HangGuard);
        await peer.Entered(2).WaitAsync(HangGuard);

        pair.TimeA.Advance(TimeSpan.FromSeconds(5));
        second.IsCompleted.Should().BeFalse();
        pair.TimeA.Advance(TimeSpan.FromSeconds(1));
        var failure = await second.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        peer.Release(2);
    }

    [Fact]
    public async Task A_cancelled_waiter_in_the_middle_of_the_queue_is_removed_at_once()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(4);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);
        using var cancellation = new CancellationTokenSource();

        var first = Call(caller, 1);
        await peer.Entered(1).WaitAsync(HangGuard);
        var second = Call(caller, 2);
        var middle = Call(caller, 3, cancellation.Token);
        var last = Call(caller, 4);
        caller.Queued.Should().Be(3);
        await cancellation.CancelAsync();

        await middle.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        caller.Queued.Should().Be(2);
        peer.Release(1);
        await peer.Entered(2).WaitAsync(HangGuard);
        peer.Release(2);
        await peer.Entered(4).WaitAsync(HangGuard);
        peer.Release(4);
        await Task.WhenAll(first, second, last).WaitAsync(HangGuard);
        peer.Seen.Should().Equal(1, 2, 4);
    }

    [Fact]
    public async Task The_lane_option_travels_as_request_meta()
    {
        await using var pair = new LoopbackPair();
        var lanes = new List<string?>();
        pair.B.Handle(
            "greet",
            SessionTestJson.Default.Greeting,
            SessionTestJson.Default.Greeting,
            (request, context, _) =>
            {
                lock (lanes)
                {
                    lanes.Add(context.Meta.GetValueOrDefault(PoolRequestMeta.Lane));
                }

                return Task.FromResult(request);
            });
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        await caller.CallAsync("greet", new Greeting("a"), SessionTestJson.Default.Greeting, SessionTestJson.Default.Greeting, new PoolCallOptions(Lane: "instance-1"), CancellationToken.None);
        await caller.CallAsync("greet", new Greeting("b"), SessionTestJson.Default.Greeting, SessionTestJson.Default.Greeting, new PoolCallOptions(), CancellationToken.None);

        lanes.Should().Equal("instance-1", null);
    }

    [Fact]
    public async Task Calls_in_flight_and_waiting_fail_as_session_ended_when_the_session_ends()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);

        var inFlight = Call(caller, 1);
        await peer.Entered(1).WaitAsync(HangGuard);
        var waiting = Call(caller, 2);
        await pair.StopAAsync();

        (await inFlight.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        (await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        peer.Release(1);
    }

    [Fact]
    public async Task A_call_on_a_disposed_caller_fails_as_session_ended()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(1);
        peer.Register(pair.B);
        await pair.StartAsync();
        var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);
        caller.Dispose();

        var call = () => Call(caller, 1);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task The_limit_plus_the_urgent_and_reserved_limits_must_stay_below_the_default_inbound_limit()
    {
        await using var pair = new LoopbackPair();
        var largest = PoolCallLimits.MaxConcurrentInbound - PoolCallLimits.MaxUrgentOutstanding - PoolCallLimits.MaxReservedOutstanding - 1;

        var accepted = () => new GatedPoolCaller(pair.A, pair.TimeA, largest).Dispose();
        var refused = () => new GatedPoolCaller(pair.A, pair.TimeA, largest + 1);

        accepted.Should().NotThrow();
        refused.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("The limit plus the urgent and reserved limits must stay below the default inbound limit of the peer.*");
    }

    [Fact]
    public async Task An_owner_at_its_limit_does_not_delay_another_owners_calls()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(21);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var owner = new PoolCallOptions(Owner: "a");

        var held = Enumerable.Range(1, 20).Select(number => Call(caller, number, owner)).ToList();
        for (var number = 1; number <= PoolCallLimits.MaxOutstandingPerOwner; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var other = Call(caller, 21, new PoolCallOptions(Owner: "b"));
        await peer.Entered(21).WaitAsync(HangGuard);
        peer.Release(21);
        await other.WaitAsync(HangGuard);

        peer.Seen.Should().BeEquivalentTo(Enumerable.Range(1, 16).Append(21));
        caller.Queued.Should().Be(4);
        for (var number = 1; number <= 20; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(held).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_owners_waiting_calls_start_in_arrival_order_as_its_slots_free_up()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(20);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var owner = new PoolCallOptions(Owner: "a");

        var calls = Enumerable.Range(1, 20).Select(number => Call(caller, number, owner)).ToList();
        for (var number = 1; number <= 16; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        for (var number = 17; number <= 20; number++)
        {
            peer.Release(number - 16);
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        peer.Seen.Take(16).Should().BeEquivalentTo(Enumerable.Range(1, 16));
        peer.Seen.Skip(16).Should().Equal(17, 18, 19, 20);
        for (var number = 1; number <= 20; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Calls_without_an_owner_are_limited_only_by_the_total()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(PoolCallLimits.MaxOutstanding + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = Enumerable.Range(1, PoolCallLimits.MaxOutstanding + 1).Select(number => Call(caller, number)).ToList();
        for (var number = 1; number <= PoolCallLimits.MaxOutstanding; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        caller.Queued.Should().Be(1);
        peer.Release(1);
        await peer.Entered(PoolCallLimits.MaxOutstanding + 1).WaitAsync(HangGuard);
        for (var number = 2; number <= PoolCallLimits.MaxOutstanding + 1; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_total_limit_still_holds_across_owners()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(65);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = new List<Task<Greeting>>();
        for (var number = 1; number <= 64; number++)
        {
            calls.Add(Call(caller, number, new PoolCallOptions(Owner: $"owner-{(number - 1) / 16}")));
        }

        calls.Add(Call(caller, 65, new PoolCallOptions(Owner: "owner-4")));
        for (var number = 1; number <= PoolCallLimits.MaxOutstanding; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        peer.Seen.Should().BeEquivalentTo(Enumerable.Range(1, PoolCallLimits.MaxOutstanding));
        caller.Queued.Should().Be(17);
        peer.Release(1);
        await peer.Entered(49).WaitAsync(HangGuard);
        peer.Seen.Should().HaveCount(PoolCallLimits.MaxOutstanding + 1);
        for (var number = 2; number <= 65; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
        peer.MaxConcurrent.Should().Be(PoolCallLimits.MaxOutstanding);
    }

    [Fact]
    public async Task A_waiting_call_of_a_full_owner_fails_at_its_deadline_and_leaves_the_queue()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(18);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var deadline = TimeSpan.FromSeconds(5);

        var held = Enumerable.Range(1, 16).Select(number => Call(caller, number, new PoolCallOptions(Owner: "a"))).ToList();
        for (var number = 1; number <= 16; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var waiting = Call(caller, 17, new PoolCallOptions(deadline, Owner: "a"));
        var queuedBehind = Call(caller, 18, new PoolCallOptions(Owner: "a"));
        caller.Queued.Should().Be(2);
        pair.TimeA.Advance(deadline);

        var failure = await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        caller.Queued.Should().Be(1);
        peer.Release(1);
        await peer.Entered(18).WaitAsync(HangGuard);
        peer.Seen.Should().NotContain(17);
        for (var number = 2; number <= 16; number++)
        {
            peer.Release(number);
        }

        peer.Release(18);
        await Task.WhenAll(held.Append(queuedBehind)).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_urgent_call_starts_while_its_owner_and_the_replica_are_at_their_limits()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(PoolCallLimits.MaxOutstanding + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = Enumerable.Range(1, PoolCallLimits.MaxOutstanding)
            .Select(number => Call(caller, number, new PoolCallOptions(Owner: $"owner-{(number - 1) / 16}")))
            .ToList();
        for (var number = 1; number <= PoolCallLimits.MaxOutstanding; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        calls.Add(Call(caller, 49, new PoolCallOptions(Owner: "owner-0", Class: PoolCallClass.Urgent)));
        await peer.Entered(49).WaitAsync(HangGuard);

        caller.Queued.Should().Be(0);
        for (var number = 1; number <= 49; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_urgent_call_beyond_the_urgent_limit_waits_for_an_urgent_slot_and_starts_before_any_queued_call()
    {
        await using var pair = new LoopbackPair();
        var urgent = PoolCallLimits.MaxUrgentOutstanding;
        var full = PoolCallLimits.MaxOutstanding;
        var peer = new GatedPeer(urgent + full + 2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = Enumerable.Range(1, urgent).Select(number => Call(caller, number, new PoolCallOptions(Class: PoolCallClass.Urgent))).ToList();
        calls.AddRange(Enumerable.Range(urgent + 1, full).Select(number => Call(caller, number, new PoolCallOptions(Owner: $"owner-{(number - urgent - 1) / 16}"))));
        for (var number = 1; number <= urgent + full; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var queued = urgent + full + 1;
        var waitingUrgent = urgent + full + 2;
        calls.Add(Call(caller, queued, new PoolCallOptions(Owner: "other")));
        calls.Add(Call(caller, waitingUrgent, new PoolCallOptions(Class: PoolCallClass.Urgent)));
        caller.Queued.Should().Be(2);
        peer.Release(1);
        await peer.Entered(waitingUrgent).WaitAsync(HangGuard);

        peer.Seen.Should().NotContain(queued);
        peer.Release(urgent + 1);
        await peer.Entered(queued).WaitAsync(HangGuard);
        for (var number = 2; number <= waitingUrgent; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_reserved_call_starts_while_every_urgent_place_is_taken()
    {
        await using var pair = new LoopbackPair();
        var urgent = PoolCallLimits.MaxUrgentOutstanding;
        var peer = new GatedPeer(urgent + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = Enumerable.Range(1, urgent).Select(number => Call(caller, number, new PoolCallOptions(Class: PoolCallClass.Urgent))).ToList();
        for (var number = 1; number <= urgent; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        calls.Add(Call(caller, urgent + 1, new PoolCallOptions(Class: PoolCallClass.Reserved)));
        await peer.Entered(urgent + 1).WaitAsync(HangGuard);

        caller.Queued.Should().Be(0);
        for (var number = 1; number <= urgent + 1; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_reserved_call_starts_while_an_owner_is_full()
    {
        await using var pair = new LoopbackPair();
        var full = PoolCallLimits.MaxOutstanding;
        var peer = new GatedPeer(full + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = Enumerable.Range(1, full)
            .Select(number => Call(caller, number, new PoolCallOptions(Owner: $"owner-{(number - 1) / 16}")))
            .ToList();
        for (var number = 1; number <= full; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        calls.Add(Call(caller, full + 1, new PoolCallOptions(Owner: "owner-0", Class: PoolCallClass.Reserved)));
        await peer.Entered(full + 1).WaitAsync(HangGuard);

        caller.Queued.Should().Be(0);
        for (var number = 1; number <= full + 1; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Reserved_calls_beyond_their_places_start_in_order()
    {
        await using var pair = new LoopbackPair();
        var places = PoolCallLimits.MaxReservedOutstanding;
        var peer = new GatedPeer(places + 3);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var reserved = new PoolCallOptions(Class: PoolCallClass.Reserved);

        var calls = Enumerable.Range(1, places + 3).Select(number => Call(caller, number, reserved)).ToList();
        for (var number = 1; number <= places; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        caller.Queued.Should().Be(3);
        peer.Seen.Should().BeEquivalentTo(Enumerable.Range(1, places));
        peer.Release(2);
        await peer.Entered(places + 1).WaitAsync(HangGuard);
        peer.Release(1);
        await peer.Entered(places + 2).WaitAsync(HangGuard);
        peer.Release(3);
        await peer.Entered(places + 3).WaitAsync(HangGuard);

        peer.Seen.Skip(places).Should().Equal(places + 1, places + 2, places + 3);
        for (var number = 1; number <= places + 3; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_finished_call_has_released_its_place_and_its_owner_before_its_task_completes()
    {
        await using var pair = new LoopbackPair();
        pair.B.Handle("gated", SessionTestJson.Default.Greeting, SessionTestJson.Default.Greeting, (request, _, _) => Task.FromResult(request));
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA, 1);
        var owner = new PoolCallOptions(Owner: "only");
        using var stop = new CancellationTokenSource();
        var overlaps = 0;
        var observer = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                _ = caller.Queued;
            }
        });
        observer.Start();

        try
        {
            for (var round = 0; round < 3000; round++)
            {
                var finished = Call(caller, round, owner);
                var watcher = Task.Run(() =>
                {
                    while (!finished.IsCompleted)
                    {
                        Thread.SpinWait(1);
                    }

                    if (caller.TrackedOwners != 0)
                    {
                        Interlocked.Increment(ref overlaps);
                    }
                });
                await finished.WaitAsync(HangGuard);
                await watcher.WaitAsync(HangGuard);
            }
        }
        finally
        {
            await stop.CancelAsync();
            observer.Join();
        }

        overlaps.Should().Be(0);
    }

    [Fact]
    public async Task An_owner_with_a_deep_backlog_does_not_delay_another_owner()
    {
        const int Backlog = 1000;
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(PoolCallLimits.MaxOutstandingPerOwner + Backlog + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var owner = new PoolCallOptions(Owner: "x");

        var calls = Enumerable.Range(1, PoolCallLimits.MaxOutstandingPerOwner + Backlog).Select(number => Call(caller, number, owner)).ToList();
        for (var number = 1; number <= PoolCallLimits.MaxOutstandingPerOwner; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var other = PoolCallLimits.MaxOutstandingPerOwner + Backlog + 1;
        calls.Add(Call(caller, other, new PoolCallOptions(Owner: "y")));
        await peer.Entered(other).WaitAsync(HangGuard);
        caller.Queued.Should().Be(Backlog);
        peer.Release(1);
        await peer.Entered(PoolCallLimits.MaxOutstandingPerOwner + 1).WaitAsync(HangGuard);

        peer.Seen.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner + 2);
        caller.Queued.Should().Be(Backlog - 1);
        for (var number = 1; number <= other; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Owners_with_queued_calls_are_served_in_turn()
    {
        await using var pair = new LoopbackPair();
        var full = PoolCallLimits.MaxOutstanding;
        var peer = new GatedPeer(full + 6);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = Enumerable.Range(1, full).Select(number => Call(caller, number, new PoolCallOptions(Owner: $"owner-{(number - 1) / 16}"))).ToList();
        for (var number = 1; number <= full; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        for (var number = full + 1; number <= full + 3; number++)
        {
            calls.Add(Call(caller, number, new PoolCallOptions(Owner: "x")));
        }

        for (var number = full + 4; number <= full + 6; number++)
        {
            calls.Add(Call(caller, number, new PoolCallOptions(Owner: "y")));
        }

        var expected = new[] { full + 1, full + 4, full + 2, full + 5, full + 3, full + 6 };
        for (var turn = 0; turn < expected.Length; turn++)
        {
            peer.Release(turn + 1);
            await peer.Entered(expected[turn]).WaitAsync(HangGuard);
        }

        peer.Seen.Skip(full).Should().Equal(expected);
        for (var number = 1; number <= full + 6; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_call_after_the_owners_queue_limit_is_refused_busy()
    {
        await using var pair = new LoopbackPair();
        var queuedLimit = PoolCallLimits.MaxQueuedPerOwner;
        var held = PoolCallLimits.MaxOutstandingPerOwner;
        var peer = new GatedPeer(held + queuedLimit + 2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var owner = new PoolCallOptions(Owner: "x");

        var calls = Enumerable.Range(1, held + queuedLimit).Select(number => Call(caller, number, owner)).ToList();
        for (var number = 1; number <= held; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        caller.Queued.Should().Be(queuedLimit);
        var refused = Call(caller, held + queuedLimit + 1, owner);
        refused.IsFaulted.Should().BeTrue();
        (await refused.Invoking(task => task).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.Busy);
        caller.Queued.Should().Be(queuedLimit);

        var other = held + queuedLimit + 2;
        calls.Add(Call(caller, other, new PoolCallOptions(Owner: "y")));
        await peer.Entered(other).WaitAsync(HangGuard);
        for (var number = 1; number <= other; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
        peer.Seen.Should().NotContain(held + queuedLimit + 1);
    }

    [Fact]
    public async Task A_queued_urgent_call_whose_deadline_passes_fails_and_frees_its_place()
    {
        await using var pair = new LoopbackPair();
        var urgent = PoolCallLimits.MaxUrgentOutstanding;
        var peer = new GatedPeer(urgent + 2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var deadline = TimeSpan.FromSeconds(5);

        var calls = Enumerable.Range(1, urgent).Select(number => Call(caller, number, new PoolCallOptions(Class: PoolCallClass.Urgent))).ToList();
        for (var number = 1; number <= urgent; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var waiting = Call(caller, urgent + 1, new PoolCallOptions(deadline, Class: PoolCallClass.Urgent));
        var behind = Call(caller, urgent + 2, new PoolCallOptions(Class: PoolCallClass.Urgent));
        caller.Queued.Should().Be(2);
        pair.TimeA.Advance(deadline);

        (await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        caller.Queued.Should().Be(1);
        peer.Release(1);
        await peer.Entered(urgent + 2).WaitAsync(HangGuard);
        peer.Seen.Should().NotContain(urgent + 1);
        for (var number = 2; number <= urgent; number++)
        {
            peer.Release(number);
        }

        peer.Release(urgent + 2);
        await Task.WhenAll(calls.Append(behind)).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_queued_reserved_call_whose_deadline_passes_fails_and_frees_its_place()
    {
        await using var pair = new LoopbackPair();
        var reserved = PoolCallLimits.MaxReservedOutstanding;
        var peer = new GatedPeer(reserved + 2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var deadline = TimeSpan.FromSeconds(5);

        var calls = Enumerable.Range(1, reserved).Select(number => Call(caller, number, new PoolCallOptions(Class: PoolCallClass.Reserved))).ToList();
        for (var number = 1; number <= reserved; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var waiting = Call(caller, reserved + 1, new PoolCallOptions(deadline, Class: PoolCallClass.Reserved));
        var behind = Call(caller, reserved + 2, new PoolCallOptions(Class: PoolCallClass.Reserved));
        caller.Queued.Should().Be(2);
        pair.TimeA.Advance(deadline);

        (await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        caller.Queued.Should().Be(1);
        peer.Release(1);
        await peer.Entered(reserved + 2).WaitAsync(HangGuard);
        peer.Seen.Should().NotContain(reserved + 1);
        for (var number = 2; number <= reserved; number++)
        {
            peer.Release(number);
        }

        peer.Release(reserved + 2);
        await Task.WhenAll(calls.Append(behind)).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_queued_reserved_call_that_is_cancelled_fails_and_frees_its_place()
    {
        await using var pair = new LoopbackPair();
        var reserved = PoolCallLimits.MaxReservedOutstanding;
        var peer = new GatedPeer(reserved + 2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        using var cancellation = new CancellationTokenSource();

        var calls = Enumerable.Range(1, reserved).Select(number => Call(caller, number, new PoolCallOptions(Class: PoolCallClass.Reserved))).ToList();
        for (var number = 1; number <= reserved; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var waiting = Call(caller, reserved + 1, new PoolCallOptions(Class: PoolCallClass.Reserved), cancellation.Token);
        var behind = Call(caller, reserved + 2, new PoolCallOptions(Class: PoolCallClass.Reserved));
        caller.Queued.Should().Be(2);
        await cancellation.CancelAsync();

        await waiting.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>().WaitAsync(HangGuard);
        caller.Queued.Should().Be(1);
        peer.Release(1);
        await peer.Entered(reserved + 2).WaitAsync(HangGuard);
        peer.Seen.Should().NotContain(reserved + 1);
        for (var number = 2; number <= reserved; number++)
        {
            peer.Release(number);
        }

        peer.Release(reserved + 2);
        await Task.WhenAll(calls.Append(behind)).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_queued_reserved_call_fails_as_session_ended_when_the_session_ends()
    {
        await using var pair = new LoopbackPair();
        var reserved = PoolCallLimits.MaxReservedOutstanding;
        var peer = new GatedPeer(reserved + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var calls = Enumerable.Range(1, reserved).Select(number => Call(caller, number, new PoolCallOptions(Class: PoolCallClass.Reserved))).ToList();
        for (var number = 1; number <= reserved; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var waiting = Call(caller, reserved + 1, new PoolCallOptions(Class: PoolCallClass.Reserved));
        caller.Queued.Should().Be(1);
        await pair.StopAAsync();

        (await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        caller.Queued.Should().Be(0);
        peer.Seen.Should().NotContain(reserved + 1);
        for (var number = 1; number <= reserved; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls.Select(call => call.ContinueWith(_ => { }))).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_queued_call_of_an_owner_whose_deadline_passes_fails_and_leaves_no_trace_of_the_owner()
    {
        await using var pair = new LoopbackPair();
        var full = PoolCallLimits.MaxOutstanding;
        var peer = new GatedPeer(full + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var deadline = TimeSpan.FromSeconds(5);

        var calls = Enumerable.Range(1, full).Select(number => Call(caller, number, new PoolCallOptions(Owner: $"owner-{(number - 1) / 16}"))).ToList();
        for (var number = 1; number <= full; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        var waiting = Call(caller, full + 1, new PoolCallOptions(deadline, Owner: "gone"));
        caller.Queued.Should().Be(1);
        caller.TrackedOwners.Should().Be(4);
        pair.TimeA.Advance(deadline);

        (await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        caller.Queued.Should().Be(0);
        caller.TrackedOwners.Should().Be(3);
        for (var number = 1; number <= full; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
        caller.TrackedOwners.Should().Be(0);
        peer.Seen.Should().NotContain(full + 1);
    }

    [Fact]
    public async Task A_cancelled_queued_call_of_an_owner_frees_its_place_in_the_queue_limit()
    {
        await using var pair = new LoopbackPair();
        var held = PoolCallLimits.MaxOutstandingPerOwner;
        var queuedLimit = PoolCallLimits.MaxQueuedPerOwner;
        var peer = new GatedPeer(held + queuedLimit + 1);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var owner = new PoolCallOptions(Owner: "x");
        using var cancellation = new CancellationTokenSource();

        var calls = Enumerable.Range(1, held + queuedLimit - 1).Select(number => Call(caller, number, owner)).ToList();
        var cancelled = Call(caller, held + queuedLimit, owner, cancellation.Token);
        caller.Queued.Should().Be(queuedLimit);
        await cancellation.CancelAsync();
        await cancelled.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        caller.Queued.Should().Be(queuedLimit - 1);

        calls.Add(Call(caller, held + queuedLimit + 1, owner));
        caller.Queued.Should().Be(queuedLimit);
        for (var number = 1; number <= held + queuedLimit + 1; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
    }

    private static JsonTypeInfo<Greeting> BlockingGreetings(TaskCompletionSource entered, TaskCompletionSource release)
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        options.Converters.Add(new BlockingGreetingConverter(entered, release));
        return options.GetTypeInfo<Greeting>();
    }

    [Fact]
    public async Task Scopes_of_one_type_share_sixteen_places()
    {
        const int Scopes = 3;
        var calls = PoolCallLimits.MaxOutstandingPerOwner * Scopes;
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(calls);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var bindings = Enumerable.Range(0, Scopes).Select(_ => Guid.NewGuid()).ToList();

        var held = Enumerable.Range(1, calls)
            .Select(number => Call(caller, number, new PoolCallOptions(Owner: PoolOwners.Type("Vendor.Thing"), Route: new PoolRoute.Binding(bindings[(number - 1) % Scopes]))))
            .ToList();
        for (var number = 1; number <= PoolCallLimits.MaxOutstandingPerOwner; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        peer.Seen.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner);
        caller.Queued.Should().Be(calls - PoolCallLimits.MaxOutstandingPerOwner);
        for (var number = 1; number <= calls; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(held).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_second_type_starts_calls_while_the_first_fills_its_places()
    {
        var first = PoolCallLimits.MaxOutstandingPerOwner + 4;
        var other = first + 1;
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(other);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var held = Enumerable.Range(1, first).Select(number => Call(caller, number, new PoolCallOptions(Owner: PoolOwners.Type("Vendor.First")))).ToList();
        for (var number = 1; number <= PoolCallLimits.MaxOutstandingPerOwner; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        held.Add(Call(caller, other, new PoolCallOptions(Owner: PoolOwners.Type("Vendor.Second"))));
        await peer.Entered(other).WaitAsync(HangGuard);

        peer.Seen.Should().BeEquivalentTo(Enumerable.Range(1, PoolCallLimits.MaxOutstandingPerOwner).Append(other));
        for (var number = 1; number <= other; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(held).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Owner_strings_of_an_instance_and_a_type_never_collide()
    {
        var instanceId = Guid.NewGuid();
        var typeSpelledAsInstance = instanceId.ToString("N");
        var typeCalls = PoolCallLimits.MaxOutstandingPerOwner + 1;
        var instanceCall = typeCalls + 1;
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(instanceCall);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var held = Enumerable.Range(1, typeCalls).Select(number => Call(caller, number, new PoolCallOptions(Owner: PoolOwners.Type(typeSpelledAsInstance)))).ToList();
        for (var number = 1; number <= PoolCallLimits.MaxOutstandingPerOwner; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }

        held.Add(Call(caller, instanceCall, new PoolCallOptions(Owner: PoolOwners.Instance(instanceId))));
        await peer.Entered(instanceCall).WaitAsync(HangGuard);

        peer.Seen.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner + 1).And.Contain(instanceCall).And.NotContain(typeCalls);
        caller.Queued.Should().Be(1);
        for (var number = 1; number <= instanceCall; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(held).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Ordered_calls_of_two_bindings_of_one_owner_do_not_wait_on_each_other()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(2);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var owner = PoolOwners.Type("Vendor.Thing");
        var bindingA = Guid.NewGuid();
        var bindingB = Guid.NewGuid();

        var parked = Call(caller, 1, new PoolCallOptions(Lane: PoolOwners.Lane(bindingA), Owner: owner, Route: new PoolRoute.Binding(bindingA)));
        await peer.Entered(1).WaitAsync(HangGuard);
        var other = Call(caller, 2, new PoolCallOptions(Lane: PoolOwners.Lane(bindingB), Owner: owner, Route: new PoolRoute.Binding(bindingB)));
        await peer.Entered(2).WaitAsync(HangGuard);
        peer.Release(2);
        await other.WaitAsync(HangGuard);

        parked.IsCompleted.Should().BeFalse();
        peer.Release(1);
        await parked.WaitAsync(HangGuard);
    }

    private const string Blocks = PoolWork.Blocks;

    private static List<Task<Greeting>> WorkCalls(GatedPoolCaller caller, int from, int to, string owner, string? work = Blocks, PoolCallClass callClass = PoolCallClass.Normal, TimeSpan? deadline = null) =>
        Enumerable.Range(from, to - from + 1)
            .Select(number => Call(caller, number, new PoolCallOptions(deadline, Owner: owner, Class: callClass, Work: work)))
            .ToList();

    private static async Task EnteredAll(GatedPeer peer, int from, int to)
    {
        for (var number = from; number <= to; number++)
        {
            await peer.Entered(number).WaitAsync(HangGuard);
        }
    }

    private static async Task ReleaseAll(GatedPeer peer, int count, params IEnumerable<Task>[] calls)
    {
        for (var number = 1; number <= count; number++)
        {
            peer.Release(number);
        }

        await Task.WhenAll(calls.SelectMany(group => group)).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Block_executions_of_three_types_cannot_take_every_place_of_the_replica()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(51);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var first = WorkCalls(caller, 1, 16, "type:a/blocks");
        var second = WorkCalls(caller, 17, 32, "type:b/blocks");
        var third = WorkCalls(caller, 33, 48, "type:c/blocks");
        await EnteredAll(peer, 1, 32);
        var instance = Call(caller, 49, new PoolCallOptions(Owner: "instance:1"));
        var ownerless = Call(caller, 50);
        var arm = Call(caller, 51, new PoolCallOptions(Owner: "type:a"));
        await EnteredAll(peer, 49, 51);

        peer.Seen.Should().BeEquivalentTo(Enumerable.Range(1, 32).Concat([49, 50, 51]));
        caller.Queued.Should().Be(16);
        await ReleaseAll(peer, 51, first, second, third, [instance, ownerless, arm]);
    }

    [Fact]
    public async Task A_freed_place_of_a_work_starts_the_owners_waiting_on_it_in_turn()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(38);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var full = WorkCalls(caller, 1, 16, "type:a/blocks").Concat(WorkCalls(caller, 17, 32, "type:b/blocks")).ToList();
        await EnteredAll(peer, 1, 32);
        var waitingC = WorkCalls(caller, 33, 35, "type:c/blocks");
        var waitingD = WorkCalls(caller, 36, 38, "type:d/blocks");
        caller.Queued.Should().Be(6);

        var expected = new[] { 33, 36, 34, 37, 35, 38 };
        for (var turn = 0; turn < expected.Length; turn++)
        {
            peer.Release(turn + 1);
            await peer.Entered(expected[turn]).WaitAsync(HangGuard);
        }

        peer.Seen.Skip(32).Should().Equal(expected);
        await ReleaseAll(peer, 38, full, waitingC, waitingD);
    }

    [Fact]
    public async Task Three_owners_waiting_on_a_full_work_are_served_in_turn()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(41);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var full = WorkCalls(caller, 1, 16, "type:a/blocks").Concat(WorkCalls(caller, 17, 32, "type:b/blocks")).ToList();
        await EnteredAll(peer, 1, 32);
        var waitingC = WorkCalls(caller, 33, 35, "type:c/blocks");
        var waitingD = WorkCalls(caller, 36, 38, "type:d/blocks");
        var waitingE = WorkCalls(caller, 39, 41, "type:e/blocks");

        var expected = new[] { 33, 36, 39, 34, 37, 40, 35, 38, 41 };
        for (var turn = 0; turn < expected.Length; turn++)
        {
            peer.Release(turn + 1);
            await peer.Entered(expected[turn]).WaitAsync(HangGuard);
        }

        peer.Seen.Skip(32).Should().Equal(expected);
        await ReleaseAll(peer, 41, full, waitingC, waitingD, waitingE);
    }

    [Fact]
    public async Task An_owner_blocked_by_its_work_does_not_hold_back_other_owners()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(53);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var full = WorkCalls(caller, 1, 16, "type:a/blocks").Concat(WorkCalls(caller, 17, 32, "type:b/blocks")).ToList();
        await EnteredAll(peer, 1, 32);
        var held = WorkCalls(caller, 33, 33, "type:c/blocks").Concat(WorkCalls(caller, 34, 34, "type:e/blocks")).ToList();
        var plain = WorkCalls(caller, 35, 50, "instance:1", work: null);
        await EnteredAll(peer, 35, 50);
        var queuedPlain = WorkCalls(caller, 51, 51, "instance:1", work: null);
        var otherPlain = WorkCalls(caller, 52, 52, "instance:2", work: null);
        caller.Queued.Should().Be(4);

        peer.Release(35);
        await peer.Entered(52).WaitAsync(HangGuard);
        peer.Seen.Should().NotContain([33, 34]);
        peer.Release(36);
        await peer.Entered(51).WaitAsync(HangGuard);
        peer.Seen.Should().NotContain([33, 34]);

        peer.Release(1);
        await peer.Entered(33).WaitAsync(HangGuard);
        peer.Release(2);
        await peer.Entered(34).WaitAsync(HangGuard);
        await ReleaseAll(peer, 52, full, held, plain, queuedPlain, otherPlain);
    }

    [Fact]
    public async Task Two_kinds_of_work_are_capped_apart()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(49);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var blocks = WorkCalls(caller, 1, 16, "type:a/blocks").Concat(WorkCalls(caller, 17, 32, "type:b/blocks")).ToList();
        await EnteredAll(peer, 1, 32);
        var heldBlock = WorkCalls(caller, 33, 33, "type:c/blocks");
        var flows = WorkCalls(caller, 34, 49, "type:d/flow", PoolWork.Flow);
        await EnteredAll(peer, 34, 49);

        peer.Seen.Should().NotContain(33);
        caller.Queued.Should().Be(1);
        await ReleaseAll(peer, 49, blocks, heldBlock, flows);
    }

    [Fact]
    public async Task An_urgent_call_ignores_the_work_cap()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(33);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);

        var full = WorkCalls(caller, 1, 16, "type:a/blocks").Concat(WorkCalls(caller, 17, 32, "type:b/blocks")).ToList();
        await EnteredAll(peer, 1, 32);
        var urgent = WorkCalls(caller, 33, 33, "type:c/blocks", callClass: PoolCallClass.Urgent);
        await peer.Entered(33).WaitAsync(HangGuard);

        caller.Queued.Should().Be(0);
        await ReleaseAll(peer, 33, full, urgent);
    }

    [Fact]
    public async Task A_call_waiting_on_its_work_fails_at_its_deadline()
    {
        await using var pair = new LoopbackPair();
        var peer = new GatedPeer(34);
        peer.Register(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var deadline = TimeSpan.FromSeconds(5);

        var full = WorkCalls(caller, 1, 16, "type:a/blocks").Concat(WorkCalls(caller, 17, 32, "type:b/blocks")).ToList();
        await EnteredAll(peer, 1, 32);
        var waiting = Call(caller, 33, new PoolCallOptions(deadline, Owner: "type:c/blocks", Work: Blocks));
        caller.Queued.Should().Be(1);
        pair.TimeA.Advance(deadline);

        var failure = await waiting.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        caller.Queued.Should().Be(0);
        caller.TrackedOwners.Should().Be(2);
        peer.Seen.Should().NotContain(33);
        var later = WorkCalls(caller, 34, 34, "type:c/blocks");
        peer.Release(1);
        await peer.Entered(34).WaitAsync(HangGuard);
        await ReleaseAll(peer, 34, full, later);
    }

    private static Task<Greeting> Call(GatedPoolCaller caller, int number, CancellationToken cancellationToken = default) =>
        Call(caller, number, new PoolCallOptions(), cancellationToken);

    private static Task<Greeting> Call(GatedPoolCaller caller, int number, PoolCallOptions options, CancellationToken cancellationToken = default) =>
        caller.CallAsync(
            "gated",
            new Greeting(number.ToString()),
            SessionTestJson.Default.Greeting,
            SessionTestJson.Default.Greeting,
            options,
            cancellationToken);

    private sealed class BlockingGreetingConverter(TaskCompletionSource entered, TaskCompletionSource release) : JsonConverter<Greeting>
    {
        public override Greeting Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Greeting value, JsonSerializerOptions options)
        {
            entered.TrySetResult();
            release.Task.Wait(HangGuard * 2);
            writer.WriteStartObject();
            writer.WriteString("Name", value.Name);
            writer.WriteEndObject();
        }
    }

    private sealed class GatedPeer
    {
        private readonly Lock gate = new();
        private readonly List<int> seen = [];
        private readonly TaskCompletionSource[] entered;
        private readonly TaskCompletionSource[] released;
        private int running;
        private int maxConcurrent;

        public GatedPeer(int count)
        {
            entered = Enumerable.Range(0, count + 1).Select(_ => NewSignal()).ToArray();
            released = Enumerable.Range(0, count + 1).Select(_ => NewSignal()).ToArray();
        }

        public IReadOnlyList<int> Seen
        {
            get
            {
                lock (gate)
                {
                    return [.. seen];
                }
            }
        }

        public int MaxConcurrent
        {
            get
            {
                lock (gate)
                {
                    return maxConcurrent;
                }
            }
        }

        public Task Entered(int number) => entered[number].Task;

        public void Release(int number) => released[number].TrySetResult();

        public void Register(IPoolHandlers session) =>
            session.Handle(
                "gated",
                SessionTestJson.Default.Greeting,
                SessionTestJson.Default.Greeting,
                async (request, _, cancellationToken) =>
                {
                    var number = int.Parse(request.Name);
                    lock (gate)
                    {
                        seen.Add(number);
                        running++;
                        maxConcurrent = Math.Max(maxConcurrent, running);
                    }

                    entered[number].TrySetResult();
                    try
                    {
                        await released[number].Task.WaitAsync(cancellationToken);
                        return request;
                    }
                    finally
                    {
                        lock (gate)
                        {
                            running--;
                        }
                    }
                });

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
