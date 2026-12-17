using System.Text;
using System.Text.Json;
using AwesomeAssertions;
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
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var answer = await caller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, new PoolCallOptions(), CancellationToken.None);

        answer.Should().Be(new PoolPingResponse(7, "b"));
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Every_other_result_becomes_the_exception_the_session_raised_for_it(CallResult result, string code)
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult(result));
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var call = () => Ping(caller, new PoolCallOptions());

        var raised = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        raised.Code.Should().Be(code);
        if (result is CallResult.Failed failed)
        {
            raised.Message.Should().Be(failed.Fault.Message);
            raised.Data.Should().Equal(failed.Fault.Data);
        }
    }

    [Fact]
    public async Task A_cluster_without_a_registered_observer_is_unreachable()
    {
        var caller = new ObserverHostCaller(new FixedObservers(null), new BindingHomes(), TimeProvider.System);

        var call = () => Ping(caller, new PoolCallOptions());

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_call_of_a_binding_goes_to_the_home_of_that_binding_a_call_without_a_binding_to_any_observer_and_a_binding_without_a_home_is_unreachable()
    {
        var homes = new BindingHomes();
        var bound = Guid.NewGuid();
        homes.Remember(bound, "replica-b");
        var observers = new FixedObservers(new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer))));
        var caller = new ObserverHostCaller(observers, homes, TimeProvider.System);

        await Ping(caller, new PoolCallOptions(Binding: bound));
        await Ping(caller, new PoolCallOptions());
        var homeless = () => Ping(caller, new PoolCallOptions(Binding: Guid.NewGuid()));

        (await homeless.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        observers.Homes.Should().Equal("replica-b", null);
    }

    [Fact]
    public async Task The_host_call_carries_the_binding_the_target_and_the_request_as_json()
    {
        var bound = Guid.NewGuid();
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer)));
        var homes = new BindingHomes();
        homes.Remember(bound, "replica-a");
        var caller = new ObserverHostCaller(new FixedObservers(observer), homes, TimeProvider.System);
        var instance = Guid.NewGuid();

        await caller.CallAsync(Target, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Binding: bound), CancellationToken.None);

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
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        var lane = new PoolCallOptions(Lane: "binding");

        var calls = Enumerable.Range(0, Events)
            .Select(index => caller.CallAsync(Target, new PoolPingResponse(index, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, lane, CancellationToken.None))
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
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        var slow = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "slow"), CancellationToken.None);

        await caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "other"), CancellationToken.None).WaitAsync(Guard);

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
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), clock);
        var first = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);
        var late = caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(5), Lane: "lane"), CancellationToken.None);
        var last = caller.CallAsync(Target, new PoolPingResponse(3, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(6));
        (await ((Func<Task>)(() => late)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        last.IsCompleted.Should().BeFalse();
        release.SetResult();
        await first.WaitAsync(Guard);
        await last.WaitAsync(Guard);

        observer.Calls.Select(call => JsonDocument.Parse(call.Payload).RootElement.GetProperty("processId").GetInt32()).Should().Equal(1, 3);
    }

    [Fact]
    public async Task A_send_that_overruns_its_deadline_holds_its_lane_until_the_send_has_finished()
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
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), clock);
        var overrun = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(5), Lane: "lane"), CancellationToken.None);
        var next = caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(6));
        (await ((Func<Task>)(() => overrun)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        observer.Calls.Should().HaveCount(1);
        next.IsCompleted.Should().BeFalse();
        release.SetResult();
        await next.WaitAsync(Guard);

        observer.Calls.Should().HaveCount(2);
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
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        using var giveUp = new CancellationTokenSource();
        var first = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);
        var abandoned = caller.CallAsync(Target, new PoolPingResponse(2, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), giveUp.Token);
        var behind = caller.CallAsync(Target, new PoolPingResponse(3, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Lane: "lane"), CancellationToken.None);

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
        var observer = new ScriptedObserver(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(40), clock, token);
            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), clock);
        var call = Ping(caller, new PoolCallOptions(Deadline: TimeSpan.FromMinutes(2)));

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
        var observer = new ScriptedObserver(async (_, token) =>
        {
            seen = token;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new CallResult.Ok(EmptyAnswer);
        });
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), clock);
        var call = Ping(caller, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(45)));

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
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);
        using var cancel = new CancellationTokenSource();
        var call = caller.CallAsync(Target, new PoolPingResponse(1, "b"), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(), cancel.Token);

        await cancel.CancelAsync();

        await ((Func<Task>)(() => call)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_request_larger_than_one_call_is_refused_before_it_is_sent()
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer)));
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var call = () => caller.CallAsync(Target, new PoolPingResponse(1, new string('x', PoolPayloadLimits.MaxEnvelopeBytes)), PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        observer.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_answer_that_does_not_fit_the_response_type_is_a_malformed_response()
    {
        var observer = new ScriptedObserver((_, _) => Task.FromResult<CallResult>(new CallResult.Ok(Encoding.UTF8.GetBytes("[1]"))));
        var caller = new ObserverHostCaller(new FixedObservers(observer), new BindingHomes(), TimeProvider.System);

        var call = () => Ping(caller, new PoolCallOptions());

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
    }

    private static Task<PoolEmpty> Ping(ObserverHostCaller caller, PoolCallOptions options) =>
        caller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
}
