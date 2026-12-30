using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Runtime;
using Orleans.Runtime.Messaging;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class GrainPoolCallerTests
{
    private const string PoolId = "garage";

    private static readonly ReadOnlyMemory<byte> EmptyAnswer = Encoding.UTF8.GetBytes("{}");

    public static TheoryData<CallResult, string> Failures => new()
    {
        { new CallResult.Failed(new Fault("handler_failed", "broke", new Dictionary<string, string> { ["k"] = "v" })), "handler_failed" },
        { new CallResult.NotRunning(), PluginCallCodes.InstanceUnknown },
        { new CallResult.Unreachable(), PoolCallCodes.SessionEnded },
        { new CallResult.Unconfirmed(), PoolCallCodes.DeadlineExceeded },
    };

    [Fact]
    public async Task An_instance_binding_is_routed_to_the_instance_grain_of_its_subject_with_the_binding_and_the_request()
    {
        var rig = new Rig();
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());

        await rig.Caller().CallAsync("plugin.test", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(9), Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        var (route, call) = rig.Grains.Calls.Should().ContainSingle().Which;
        route.Should().Be(new PoolCallRoute.Instance(binding.SubjectId));
        call.Binding.Should().Be(binding.BindingId);
        call.Target.Should().Be("plugin.test");
        call.Deadline.Should().Be(TimeSpan.FromSeconds(9));
    }

    [Fact]
    public async Task An_instance_route_reaches_the_instance_grain_of_its_key_without_a_local_binding_and_carries_no_binding()
    {
        var rig = new Rig();
        var instance = Guid.NewGuid();

        await rig.Caller().CallAsync("plugin.test", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(9), Route: new PoolRoute.Instance(instance)), CancellationToken.None);

        var (route, call) = rig.Grains.Calls.Should().ContainSingle().Which;
        route.Should().Be(new PoolCallRoute.Instance(instance));
        call.Binding.Should().BeNull();
        call.Target.Should().Be("plugin.test");
    }

    [Fact]
    public async Task An_instance_route_answers_a_pool_that_does_not_run_the_instance_as_the_error_of_an_unknown_instance()
    {
        var rig = new Rig { Script = (_, _) => Task.FromResult<CallResult>(new CallResult.NotRunning()) };

        var call = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Instance(Guid.NewGuid())), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_feed_reaches_the_instance_grain_of_its_key_as_one_delivery()
    {
        var rig = new Rig();
        var instance = Guid.NewGuid();
        var delivery = new FeedDelivery(FeedChannel.Typed, Encoding.UTF8.GetBytes("{}"), Guid.NewGuid(), 1);

        await rig.Caller().FeedAsync(instance, delivery);

        rig.Grains.Fed.Should().ContainSingle().Which.Should().Be((instance, delivery));
        rig.Grains.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_feed_to_a_pool_that_is_not_connected_is_refused_as_a_session_that_ended_and_reaches_no_grain()
    {
        var rig = new Rig { Result = new PoolClientResult.NotConnected("down") };

        var feed = () => rig.Caller().FeedAsync(Guid.NewGuid(), new FeedDelivery(FeedChannel.State, Encoding.UTF8.GetBytes("{}"), Guid.NewGuid(), 1));

        (await feed.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Grains.Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_binding_is_routed_to_the_scope_grain_of_its_type_and_binding()
    {
        var rig = new Rig();
        var subject = Guid.NewGuid();
        var binding = rig.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);

        await rig.Caller().CallAsync("plugin.block.execute", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        rig.Grains.Calls.Should().ContainSingle().Which.Route.Should().Be(new PoolCallRoute.Scope($"fixture.plugin/{binding.BindingId:N}"));
    }

    [Fact]
    public async Task A_call_whose_binding_is_unknown_or_absent_is_refused_without_reaching_a_grain()
    {
        var rig = new Rig();

        var unknown = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(Guid.NewGuid())), CancellationToken.None);
        var absent = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(), CancellationToken.None);

        (await unknown.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await absent.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Grains.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_of_a_binding_that_has_ended_is_refused_as_a_session_that_ended()
    {
        var rig = new Rig();
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());
        binding.End();

        var call = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Grains.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_binding_that_ends_during_the_call_ends_the_call_as_a_session_that_ended()
    {
        var rig = new Rig { Script = async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new CallResult.Unreachable(); } };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());
        var call = rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        binding.End();

        (await ((Func<Task>)(() => call)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task An_ok_result_is_the_response_of_the_caller()
    {
        var rig = new Rig { Script = (_, _) => Task.FromResult<CallResult>(new CallResult.Ok(Encoding.UTF8.GetBytes("{\"processId\":3,\"build\":\"b\"}"))) };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());

        var answer = await rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolPingJson.Default.PoolPingResponse, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        answer.Should().Be(new PoolPingResponse(3, "b"));
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Every_other_result_becomes_the_exception_the_session_raised_for_it(CallResult result, string code)
    {
        var rig = new Rig { Script = (_, _) => Task.FromResult(result) };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());

        var call = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        var raised = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        raised.Code.Should().Be(code);
        if (result is CallResult.Failed failed)
        {
            raised.Message.Should().Be(failed.Fault.Message);
            raised.Data.Should().Equal(failed.Fault.Data);
        }
    }

    [Fact]
    public async Task A_message_the_transport_rejected_is_unreachable_and_any_other_transport_failure_is_unconfirmed()
    {
        var rig = new Rig();
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());
        var options = new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId));

        rig.Script = (_, _) => throw new GatewayTooBusyException();
        await Raised(rig, options, PoolCallCodes.SessionEnded);
        rig.Script = (_, _) => throw new TimeoutException("response timeout");
        await Raised(rig, options, PoolCallCodes.DeadlineExceeded);
        rig.Script = (_, _) => throw new InvalidOperationException("no idea");
        await Raised(rig, options, PoolCallCodes.DeadlineExceeded);
    }

    private static async Task Raised(Rig rig, PoolCallOptions options, string code)
    {
        var call = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(code);
    }

    [Fact]
    public async Task A_call_with_a_deadline_longer_than_the_default_response_timeout_of_the_transport_waits_for_its_answer()
    {
        var rig = new Rig();
        rig.Script = async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(40), rig.Clock, token);
            return new CallResult.Ok(EmptyAnswer);
        };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());
        var call = rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromMinutes(2), Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        rig.Clock.Advance(TimeSpan.FromSeconds(31));
        await Task.Yield();
        call.IsCompleted.Should().BeFalse();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));

        await call.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task A_call_that_is_not_answered_within_its_deadline_is_unconfirmed_and_the_grain_call_is_cancelled()
    {
        var rig = new Rig();
        CancellationToken seen = default;
        rig.Script = async (_, token) =>
        {
            seen = token;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new CallResult.Ok(EmptyAnswer);
        };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());
        var call = rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(45), Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        rig.Clock.Advance(TimeSpan.FromSeconds(46));

        (await ((Func<Task>)(() => call)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        seen.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_scope_call_in_flight_when_the_client_of_its_pool_loses_the_connection_is_a_session_that_ended_with_or_without_a_deadline()
    {
        using var lost = new CancellationTokenSource();
        var rig = new Rig { Script = async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new CallResult.Unreachable(); }, Lost = lost.Token };
        var binding = rig.Bind(PooledBindingKind.Type, "fixture.plugin", Guid.NewGuid());
        var unbounded = rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);
        var bounded = rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(45), Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        await lost.CancelAsync();

        var raised = (await ((Func<Task>)(() => unbounded)).Should().ThrowAsync<PoolCallException>()).Which;
        raised.Code.Should().Be(PoolCallCodes.SessionEnded);
        raised.Message.Should().Contain("connection").And.Contain("not known");
        bounded.IsCompleted.Should().BeFalse();
        rig.Clock.Advance(TimeSpan.FromSeconds(46));
        (await ((Func<Task>)(() => bounded)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task An_instance_call_in_flight_when_the_client_of_its_pool_loses_the_connection_is_a_timeout_whose_effect_is_not_known()
    {
        using var lost = new CancellationTokenSource();
        var rig = new Rig { Script = async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new CallResult.Unreachable(); }, Lost = lost.Token };
        var call = rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(45), Route: new PoolRoute.Instance(Guid.NewGuid())), CancellationToken.None);

        await lost.CancelAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(46));

        var raised = (await ((Func<Task>)(() => call)).Should().ThrowAsync<PoolCallException>()).Which;
        raised.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        raised.Message.Should().Contain("not known");
        new PoolFailures().Map(raised, PoolId).Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_caller_that_cancels_gets_a_cancellation_and_not_a_result()
    {
        var rig = new Rig { Script = async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new CallResult.Unreachable(); } };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());
        using var cancel = new CancellationTokenSource();
        var call = rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), cancel.Token);

        await cancel.CancelAsync();

        await ((Func<Task>)(() => call)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_pool_the_client_is_not_connected_to_is_a_session_that_ended_with_the_reason_of_the_client()
    {
        var rig = new Rig { Result = new PoolClientResult.NotConnected("no gateway answers") };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());

        var call = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        var raised = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        raised.Code.Should().Be(PoolCallCodes.SessionEnded);
        raised.Message.Should().Contain("no gateway answers");
        rig.Grains.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_without_a_client_is_a_session_that_ended()
    {
        var rig = new Rig { Result = new PoolClientResult.Unknown() };
        var binding = rig.Bind(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid());

        var call = () => rig.Caller().CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_call_names_the_backend_process_that_sends_it()
    {
        var rig = new Rig();

        await Command(rig.Caller(), Guid.NewGuid());

        rig.Grains.Calls.Should().ContainSingle().Which.Call.Caller.Should().Be("backend-test");
    }

    [Fact]
    public async Task Calls_of_one_instance_beyond_its_places_wait_while_another_instance_and_a_health_read_go_on()
    {
        var answers = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Guid.NewGuid();
        var rig = new Rig();
        rig.Grains.Script = (_, _) => rig.Grains.Calls[^1].Route == new PoolCallRoute.Instance(slow)
            ? answers.Task
            : Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer));
        var caller = rig.Caller();
        var waiting = Enumerable.Range(0, 100).Select(_ => Command(caller, slow)).ToList();

        await Command(caller, Guid.NewGuid());
        await Command(caller, Guid.NewGuid(), PoolCallClass.Urgent);

        rig.Grains.Calls.Count(sent => sent.Route == new PoolCallRoute.Instance(slow)).Should().Be(PoolCallLimits.MaxOutstandingPerOwner);
        answers.SetResult(new CallResult.Ok(EmptyAnswer));
        await Task.WhenAll(waiting);
        rig.Grains.Calls.Should().HaveCount(102);
    }

    [Fact]
    public async Task A_call_that_waited_is_sent_with_what_is_left_of_its_deadline()
    {
        var answers = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig { Script = (_, _) => answers.Task };
        var caller = rig.Caller();
        var instance = Guid.NewGuid();
        var calls = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner + 1).Select(_ => Command(caller, instance)).ToList();

        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        answers.SetResult(new CallResult.Ok(EmptyAnswer));
        await Task.WhenAll(calls);

        rig.Grains.Calls[^1].Call.Deadline.Should().Be(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task The_calls_that_still_wait_when_the_callers_are_disposed_end_as_a_session_that_ended()
    {
        var answers = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig { Script = (_, _) => answers.Task };
        var callers = rig.Callers();
        var instance = Guid.NewGuid();
        var sent = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner).Select(_ => Command(callers.For(PoolId), instance)).ToList();
        var waiting = Command(callers.For(PoolId), instance);

        callers.Dispose();

        (await ((Func<Task>)(() => waiting)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        answers.SetResult(new CallResult.Ok(EmptyAnswer));
        await Task.WhenAll(sent);
    }

    private static Task<PoolEmpty> Command(IPoolCaller caller, Guid instance, PoolCallClass callClass = PoolCallClass.Normal) =>
        caller.CallAsync("plugin.test", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(30), Owner: PoolOwners.Instance(instance), Class: callClass, Route: new PoolRoute.Instance(instance)), CancellationToken.None);

    private sealed class Rig
    {
        private readonly PooledBindings bindings = new();

        public FakeTimeProvider Clock { get; } = new();

        public RecordingGrains Grains { get; } = new();

        public Func<PoolCall, CancellationToken, Task<CallResult>> Script
        {
            get => Grains.Script;
            set => Grains.Script = value;
        }

        public PoolClientResult? Result { get; set; }

        public CancellationToken Lost { get; set; }

        public PooledBinding Bind(PooledBindingKind kind, string pluginTypeId, Guid subject)
        {
            var binding = new PooledBinding(kind, pluginTypeId, subject, PoolReplicaId.New(), Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>());
            bindings.Bind(binding);
            return binding;
        }

        public GrainPoolCaller Caller() => Callers().For(PoolId);

        public GrainPoolCallers Callers()
        {
            var clients = Substitute.For<IPoolClients>();
            clients.For(PoolId).Returns(_ => Result ?? new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>(), Lost));
            return new GrainPoolCallers(clients, bindings, "backend-test", Clock, _ => Grains);
        }
    }

    private sealed class RecordingGrains : IPoolGrains
    {
        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        private readonly List<(Guid Instance, FeedDelivery Delivery)> fed = [];

        public IReadOnlyList<(Guid Instance, FeedDelivery Delivery)> Fed
        {
            get
            {
                lock (fed)
                {
                    return [.. fed];
                }
            }
        }

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery)
        {
            lock (fed)
            {
                fed.Add((instanceId, delivery));
            }

            return Task.CompletedTask;
        }

        private readonly List<(PoolCallRoute Route, PoolCall Call)> calls = [];

        public Func<PoolCall, CancellationToken, Task<CallResult>> Script { get; set; } = (_, _) => Task.FromResult<CallResult>(new CallResult.Ok(EmptyAnswer));

        public IReadOnlyList<(PoolCallRoute Route, PoolCall Call)> Calls
        {
            get
            {
                lock (calls)
                {
                    return [.. calls];
                }
            }
        }

        public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken)
        {
            lock (calls)
            {
                calls.Add((route, call));
            }

            return Script(call, cancellationToken);
        }
    }
}
