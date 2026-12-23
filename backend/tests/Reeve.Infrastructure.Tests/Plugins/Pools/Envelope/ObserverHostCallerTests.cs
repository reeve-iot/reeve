using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class ObserverHostCallerTests
{
    private const string Target = "host.test";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly ReadOnlyMemory<byte> EmptyAnswer = Encoding.UTF8.GetBytes("{}");

    public static TheoryData<CallResult, string> Failures => new()
    {
        { new CallResult.Failed(new Fault("host_failed", "the host said no", new Dictionary<string, string> { ["k"] = "v" })), "host_failed" },
        { new CallResult.NotRunning(), PluginCallCodes.InstanceUnknown },
        { new CallResult.Unreachable(), PoolCallCodes.SessionEnded },
        { new CallResult.Unconfirmed(), PoolCallCodes.DeadlineExceeded },
    };

    [Fact]
    public async Task An_ok_result_is_the_response_the_caller_asked_for()
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(Encoding.UTF8.GetBytes("{\"processId\":7,\"build\":\"b\"}"))));
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var answer = await caller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolPingJson.Default.PoolPingResponse, new PoolCallOptions(), CancellationToken.None);

        answer.Should().Be(new PoolPingResponse(7, "b"));
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Every_other_result_becomes_the_exception_the_session_raised_for_it(CallResult result, string code)
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult(result));
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var call = () => Ping(caller, new PoolCallOptions());

        var raised = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        raised.Code.Should().Be(code);
        if (result is CallResult.Failed failed)
        {
            raised.Message.Should().Be(failed.Fault.Message);
            raised.Data.Should().Equal(failed.Fault.Data);
        }
    }

    public static TheoryData<CallResult, bool> BindingAnswers => new()
    {
        { new CallResult.NotRunning(), false },
        { new CallResult.Failed(new Fault(PluginCallCodes.InstanceUnknown, "The binding is not bound here.", new Dictionary<string, string>())), true },
        { new CallResult.Failed(new Fault("host_failed", "the host said no", new Dictionary<string, string>())), false },
        { new CallResult.Unreachable(), false },
        { new CallResult.Unconfirmed(), false },
        { new CallResult.Ok(EmptyAnswer), false },
    };

    [Theory]
    [MemberData(nameof(BindingAnswers))]
    public async Task A_binding_is_refused_by_its_home_only_when_the_home_answers_that_it_does_not_know_it(CallResult result, bool refused)
    {
        var homes = new BindingHomes();
        var bound = Guid.NewGuid();
        homes.Remember(bound, "replica-b");
        var observer = new ScriptedObserver((_, _) => Task.FromResult(result));
        var caller = CallerOf(new FixedObservers(observer), homes, TimeProvider.System);

        try
        {
            await Ping(caller, new PoolCallOptions(Route: new PoolRoute.Binding(bound)));
        }
        catch (PoolCallException)
        {
        }

        homes.RefusedOf(bound).IsCancellationRequested.Should().Be(refused);
    }

    [Fact]
    public async Task A_cluster_without_a_registered_observer_is_unreachable()
    {
        var caller = CallerOf(new FixedObservers(null), new BindingHomes(), TimeProvider.System);

        var call = () => Ping(caller, new PoolCallOptions());

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_call_of_a_binding_goes_to_the_home_of_that_binding_a_call_without_a_binding_to_any_observer_and_a_binding_without_a_home_is_unreachable()
    {
        var homes = new BindingHomes();
        var bound = Guid.NewGuid();
        homes.Remember(bound, "replica-b");
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer)));
        var caller = CallerOf(new FixedObservers(observer), homes, TimeProvider.System);

        await Ping(caller, new PoolCallOptions(Route: new PoolRoute.Binding(bound)));
        await Ping(caller, new PoolCallOptions());
        var homeless = () => Ping(caller, new PoolCallOptions(Route: new PoolRoute.Binding(Guid.NewGuid())));

        (await homeless.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        observer.Calls.Select(call => call.Home).Should().Equal("replica-b", null);
    }

    [Fact]
    public async Task Every_host_call_names_the_pool_process_that_sends_it()
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer)));
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System, "silo-a");

        await Ping(caller, new PoolCallOptions());

        observer.Calls.Select(call => call.Caller).Should().Equal("silo-a");
    }

    [Fact]
    public async Task The_host_call_carries_the_binding_the_target_and_the_request_as_json()
    {
        var bound = Guid.NewGuid();
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer)));
        var homes = new BindingHomes();
        homes.Remember(bound, "replica-a");
        var caller = CallerOf(new FixedObservers(observer), homes, TimeProvider.System);
        var instance = Guid.NewGuid();

        await caller.CallAsync(Target, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(bound)), CancellationToken.None);

        var sent = observer.Calls.Should().ContainSingle().Which;
        sent.Binding.Should().Be(bound);
        sent.Target.Should().Be(Target);
        JsonDocument.Parse(sent.Payload).RootElement.GetProperty("instanceId").GetGuid().Should().Be(instance);
    }

    [Fact]
    public async Task Calls_of_one_lane_reach_the_observer_one_after_the_other_in_the_order_they_were_made()
    {
        const int Events = 1000;
        var random = new Random(7);
        var arrived = new List<int>();
        var running = 0;
        var overlapped = false;
        var observer = new ScriptedObserver(async (call, _) =>
        {
            if (Interlocked.Increment(ref running) > 1)
            {
                overlapped = true;
            }

            await Task.Delay(random.Next(0, 2));
            arrived.Add(JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32());
            Interlocked.Decrement(ref running);
            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        var lane = new PoolCallOptions(Lane: "binding");

        var calls = Enumerable.Range(0, Events)
            .Select(index => caller.CallAsync(Target, new PoolPingResponse(index, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, lane, CancellationToken.None))
            .ToList();
        await Task.WhenAll(calls).WaitAsync(Guard);

        arrived.Should().Equal(Enumerable.Range(0, Events));
        overlapped.Should().BeFalse();
    }

    [Fact]
    public async Task Calls_of_different_lanes_do_not_wait_for_each_other()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver(async (call, _) =>
        {
            if (JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32() == 1)
            {
                await release.Task;
            }

            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        var slow = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "slow"), CancellationToken.None);

        await caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "other"), CancellationToken.None).WaitAsync(Guard);

        slow.IsCompleted.Should().BeFalse();
        release.SetResult();
        await slow.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_call_that_waits_in_its_lane_past_its_deadline_fails_without_being_sent_and_leaves_the_lane_in_order()
    {
        var clock = new FakeTimeProvider();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver(async (call, _) =>
        {
            if (JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32() == 1)
            {
                await release.Task;
            }

            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), clock);
        var first = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);
        var late = caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(5), Lane: "lane"), CancellationToken.None);
        var last = caller.CallAsync(Target, new PoolPingResponse(3, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(6));
        (await ((Func<Task>)(() => late)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        last.IsCompleted.Should().BeFalse();
        release.SetResult();
        await first.WaitAsync(Guard);
        await last.WaitAsync(Guard);

        observer.Calls.Select(call => JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32()).Should().Equal(1, 3);
    }

    [Fact]
    public async Task A_lane_is_free_shortly_after_the_deadline_of_a_call_whose_answer_is_lost_although_its_replica_stays_live()
    {
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver((call, _) =>
        {
            if (JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32() != 1)
            {
                return Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer));
            }

            entered.TrySetResult();
            return lost.Task;
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), clock);
        var options = new PoolCallOptions(Deadline: TimeSpan.FromSeconds(30), Lane: "lane");
        var first = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
        await entered.Task.WaitAsync(Guard);
        clock.Advance(TimeSpan.FromSeconds(30));
        (await ((Func<Task>)(() => first.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);

        var behind = caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
        observer.Calls.Should().ContainSingle();
        clock.Advance(TimeSpan.FromSeconds(29));

        await behind.WaitAsync(Guard);
        lost.SetResult(new CallResult.Ok(EmptyAnswer));
    }

    [Fact]
    public async Task A_caller_that_gives_up_while_waiting_in_its_lane_does_not_block_the_calls_behind_it()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver(async (call, _) =>
        {
            if (JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32() == 1)
            {
                await release.Task;
            }

            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        using var giveUp = new CancellationTokenSource();
        var first = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);
        var abandoned = caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), giveUp.Token);
        var behind = caller.CallAsync(Target, new PoolPingResponse(3, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);

        await giveUp.CancelAsync();
        await ((Func<Task>)(() => abandoned)).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();
        await first.WaitAsync(Guard);
        await behind.WaitAsync(Guard);

        observer.Calls.Select(call => JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32()).Should().Equal(1, 3);
    }

    [Fact]
    public async Task A_call_with_a_deadline_longer_than_the_default_response_timeout_of_the_transport_is_answered_when_the_observer_answers_within_it()
    {
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver(async (_, token) =>
        {
            var answer = Task.Delay(TimeSpan.FromSeconds(40), clock, token);
            entered.TrySetResult();
            await answer;
            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), clock);
        var call = Ping(caller, new PoolCallOptions(Deadline: TimeSpan.FromMinutes(2)));
        await entered.Task.WaitAsync(Guard);

        clock.Advance(TimeSpan.FromSeconds(31));
        await Task.Yield();
        call.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(10));

        await call.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_call_the_observer_does_not_answer_within_its_deadline_is_unconfirmed_and_its_token_is_cancelled()
    {
        var clock = new FakeTimeProvider();
        CancellationToken seen = default;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver(async (_, token) =>
        {
            seen = token;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), clock);
        var call = Ping(caller, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(45)));
        await entered.Task.WaitAsync(Guard);

        clock.Advance(TimeSpan.FromSeconds(46));

        (await ((Func<Task>)(() => call)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        seen.IsCancellationRequested.Should().BeTrue();
        observer.Calls.Single().Deadline.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task A_caller_that_cancels_gets_a_cancellation_and_not_a_result()
    {
        var observer = new ScriptedObserver(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        using var cancel = new CancellationTokenSource();
        var call = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(), cancel.Token);

        await cancel.CancelAsync();

        await ((Func<Task>)(() => call)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_request_larger_than_one_call_is_refused_before_it_is_sent()
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer)));
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var call = () => caller.CallAsync(Target, new PoolPingResponse(1, new string('x', PoolPayloadLimits.MaxEnvelopeBytes)), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        observer.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_answer_that_does_not_fit_the_response_type_is_a_malformed_response()
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(Encoding.UTF8.GetBytes("[1]"))));
        var caller = CallerOf(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var call = () => Ping(caller, new PoolCallOptions());

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
    }

    [Fact]
    public async Task Calls_of_one_instance_keep_going_to_one_replica_and_name_no_binding_and_no_home()
    {
        var pair = new Pair(_ => new CallResult.Ok(EmptyAnswer));
        var instance = new PoolRoute.Instance(Guid.NewGuid());

        for (var call = 0; call < 5; call++)
        {
            await Ping(pair.Caller, new PoolCallOptions(Route: instance));
        }

        pair.Asked.Should().HaveCount(5);
        pair.Asked.Distinct().Should().ContainSingle();
        pair.Calls.Should().OnlyContain(call => call.Binding == null && call.Home == null);
    }

    [Fact]
    public async Task An_instance_call_whose_replica_is_unreachable_is_answered_by_the_next_one_which_then_keeps_the_instance()
    {
        string? down = null;
        var pair = new Pair(replica => replica == (down ??= replica) ? new CallResult.Unreachable() : new CallResult.Ok(EmptyAnswer));
        var options = new PoolCallOptions(Route: new PoolRoute.Instance(Guid.NewGuid()));

        await Ping(pair.Caller, options);
        await Ping(pair.Caller, options);

        var other = down == "replica-a" ? "replica-b" : "replica-a";
        pair.Asked.Should().Equal(down, other, other);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_instance_call_that_reaches_no_replica_is_given_up_after_the_second_one(bool mayRepeat)
    {
        var pair = new Pair(_ => new CallResult.Unreachable());

        var call = () => Ping(pair.Caller, new PoolCallOptions(Route: new PoolRoute.Instance(Guid.NewGuid(), mayRepeat)));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        pair.Asked.Should().BeEquivalentTo("replica-a", "replica-b");
    }

    [Fact]
    public async Task An_instance_call_that_was_sent_and_not_answered_is_not_repeated()
    {
        var pair = new Pair(_ => new CallResult.Unconfirmed());

        var call = () => Ping(pair.Caller, new PoolCallOptions(Route: new PoolRoute.Instance(Guid.NewGuid())));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        pair.Asked.Should().ContainSingle();
    }

    [Fact]
    public async Task An_instance_call_that_may_be_repeated_is_repeated_once_at_the_next_replica_when_it_was_not_answered()
    {
        string? silent = null;
        var pair = new Pair(replica => replica == (silent ??= replica) ? new CallResult.Unconfirmed() : new CallResult.Ok(EmptyAnswer));

        await Ping(pair.Caller, new PoolCallOptions(Route: new PoolRoute.Instance(Guid.NewGuid(), MayRepeat: true)));

        pair.Asked.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_repeatable_call_that_used_up_its_deadline_at_a_silent_replica_has_its_deadline_again_at_the_next_one()
    {
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? silent = null;
        var pair = new Pair(
            async (replica, token) =>
            {
                if (replica != (silent ??= replica))
                {
                    return new CallResult.Ok(EmptyAnswer);
                }

                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new CallResult.Ok(EmptyAnswer);
            },
            clock);
        var call = Ping(pair.Caller, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(30), Route: new PoolRoute.Instance(Guid.NewGuid(), MayRepeat: true)));
        await entered.Task.WaitAsync(Guard);

        clock.Advance(TimeSpan.FromSeconds(31));

        await call.WaitAsync(Guard);
        pair.Calls.Select(sent => sent.Deadline).Should().Equal(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_call_of_a_scope_or_to_a_named_replica_never_moves_to_another_replica(bool scope)
    {
        var binding = Guid.NewGuid();
        var pair = new Pair(_ => new CallResult.Unreachable());
        pair.Homes.Remember(binding, "replica-b");

        var call = () => Ping(pair.Caller, new PoolCallOptions(Route: scope ? new PoolRoute.Binding(binding) : new PoolRoute.Replica("replica-b")));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        pair.Asked.Should().Equal("replica-b");
    }

    [Fact]
    public async Task A_call_without_a_route_goes_to_the_next_replica_when_the_first_is_unreachable_but_not_when_it_does_not_answer()
    {
        var first = new Pair(replica => replica == "replica-a" ? new CallResult.Unreachable() : new CallResult.Ok(EmptyAnswer));
        var silent = new Pair(_ => new CallResult.Unconfirmed());

        await Ping(first.Caller, new PoolCallOptions());
        var unanswered = () => Ping(silent.Caller, new PoolCallOptions());

        (await unanswered.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        first.Asked.Should().Equal("replica-a", "replica-b");
        silent.Asked.Should().Equal("replica-a");
    }

    [Fact]
    public async Task A_lane_waits_for_the_repeat_at_the_next_replica_so_that_a_later_call_never_overtakes_an_earlier_one()
    {
        var repeated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? silent = null;
        var pair = new Pair(async (replica, _) =>
        {
            if (replica == (silent ??= replica))
            {
                return new CallResult.Unreachable();
            }

            repeated.TrySetResult();
            await release.Task;
            return new CallResult.Ok(EmptyAnswer);
        });
        var options = new PoolCallOptions(Lane: "instance", Route: new PoolRoute.Instance(Guid.NewGuid()));
        var earlier = pair.Caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
        var later = pair.Caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolPingJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
        await repeated.Task.WaitAsync(Guard);

        NumbersOf(pair).Should().Equal(1, 1);
        release.SetResult();
        await Task.WhenAll(earlier, later).WaitAsync(Guard);

        NumbersOf(pair).Should().Equal(1, 1, 2);
    }

    [Fact]
    public async Task An_instance_call_in_flight_to_a_replica_that_leaves_the_registry_is_cut()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pair = new Pair(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new CallResult.Ok(EmptyAnswer);
        });
        var call = Ping(pair.Caller, new PoolCallOptions(Route: new PoolRoute.Instance(Guid.NewGuid())));
        await entered.Task.WaitAsync(Guard);

        pair.Registered.Clear();
        await pair.Replicas.ReadAsync(CancellationToken.None);

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_replica_that_was_lost_and_registers_again_answers_calls_although_the_list_is_not_complete()
    {
        var pair = new Pair(_ => new CallResult.Ok(EmptyAnswer));
        var options = new PoolCallOptions(Route: new PoolRoute.Replica("replica-a"));
        var registered = pair.Registered.ToList();
        await Ping(pair.Caller, options);
        pair.Registered.Clear();
        await pair.Replicas.ReadAsync(CancellationToken.None);
        pair.Registered.AddRange(registered);
        pair.Complete = false;

        await Ping(pair.Caller, options);

        pair.Asked.Should().Equal("replica-a", "replica-a");
    }

    [Fact]
    public async Task A_repeatable_call_that_was_sent_without_an_answer_stays_unconfirmed_when_the_next_replica_is_unreachable()
    {
        string? silent = null;
        var pair = new Pair(replica => replica == (silent ??= replica) ? new CallResult.Unconfirmed() : new CallResult.Unreachable());

        var call = () => Ping(pair.Caller, new PoolCallOptions(Route: new PoolRoute.Instance(Guid.NewGuid(), MayRepeat: true)));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        pair.Asked.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_replica_that_registered_since_the_last_read_answers_the_first_call_that_needs_it()
    {
        var pair = new Pair(_ => new CallResult.Ok(EmptyAnswer));
        var late = pair.Registered[1];
        pair.Registered.Remove(late);
        await pair.Replicas.ReadAsync(CancellationToken.None);
        pair.Registered.Add(late);

        await Ping(pair.Caller, new PoolCallOptions(Route: new PoolRoute.Replica(late.ReplicaId)));

        pair.Asked.Should().Equal(late.ReplicaId);
    }

    private static IEnumerable<int> NumbersOf(Pair pair) =>
        pair.Calls.Select(call => JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32());

    private static ObserverHostCaller CallerOf(IHostObservers observers, BindingHomes homes, TimeProvider clock, string process = "silo-test") =>
        new(new HostReplicas(observers, homes, clock, NullLogger.Instance), homes, clock, process);

    private static Task<PoolEmpty> Ping(ObserverHostCaller caller, PoolCallOptions options) =>
        caller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);

    private sealed class Pair : IHostObservers
    {
        private readonly List<(string Replica, HostCall Call)> asked = [];

        public Pair(Func<string, CallResult> answer)
            : this((replica, _) => Task.FromResult(answer(replica)))
        {
        }

        public Pair(Func<string, CancellationToken, Task<CallResult>> answer, TimeProvider? clock = null)
        {
            Registered = [.. new[] { "replica-a", "replica-b" }.Select(id => new LiveReplica(id, "1", null, new ScriptedObserver((call, token) =>
            {
                lock (asked)
                {
                    asked.Add((id, call));
                }

                return answer(id, token);
            })))];
            Replicas = new HostReplicas(this, Homes, clock ?? TimeProvider.System, NullLogger.Instance);
            Caller = new ObserverHostCaller(Replicas, Homes, clock ?? TimeProvider.System, "silo-test");
        }

        public bool Complete { get; set; } = true;

        public List<LiveReplica> Registered { get; }

        public BindingHomes Homes { get; } = new();

        public HostReplicas Replicas { get; }

        public ObserverHostCaller Caller { get; }

        public IReadOnlyList<string> Asked
        {
            get
            {
                lock (asked)
                {
                    return [.. asked.Select(entry => entry.Replica)];
                }
            }
        }

        public IReadOnlyList<HostCall> Calls
        {
            get
            {
                lock (asked)
                {
                    return [.. asked.Select(entry => entry.Call)];
                }
            }
        }

        public Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LiveReplicas(Complete, [.. Registered]));
    }
}
