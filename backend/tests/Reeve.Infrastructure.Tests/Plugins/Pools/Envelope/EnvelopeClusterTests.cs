using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class EnvelopeClusterTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private readonly List<(string Replica, Guid Binding)> hostCalls = [];
    private readonly List<(string Replica, int Index)> numbered = [];
    private readonly List<BackendReplica> replicas = [];

    private readonly FakeTimeProvider hostClock = new();
    private readonly FakeTimeProvider messagingClock = new();
    private readonly TaskCompletionSource handlerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource handlerGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private EnvelopeCluster cluster = null!;
    private string seenOnPool = string.Empty;

    public async ValueTask InitializeAsync() =>
        cluster = await EnvelopeCluster.StartAsync(RegisterInstanceTargets, RegisterScopeTargets, hostClock);

    private static void RegisterScopeTargets(PoolHandlerRegistry handlers) =>
        handlers.Handle("test.scope.probe", PoolProtocolJson.Default.PoolEmpty, PoolPingJson.Default.PoolPingResponse, (_, context, _) =>
            Task.FromResult(new PoolPingResponse(1, $"{context.Meta[PoolRequestMeta.Binding]}|{context.Meta[PoolRequestMeta.Subject]}|{context.Meta[PoolRequestMeta.Type]}")));

    private void RegisterInstanceTargets(PoolHandlerRegistry handlers)
    {
        {
            var empty = PoolProtocolJson.Default.PoolEmpty;
            var ping = PoolPingJson.Default.PoolPingResponse;
            handlers.Handle("test.instance.probe", PoolPluginJson.Default.InstanceRef, ping, (request, context, _) =>
                Task.FromResult(new PoolPingResponse(1, $"{context.Meta[PoolRequestMeta.Binding]}|{context.Meta[PoolRequestMeta.Subject]:N}|{request.InstanceId:N}")));
            handlers.Handle("test.blocked", PoolPluginJson.Default.InstanceRef, empty, async (_, _, _) =>
            {
                handlerEntered.TrySetResult();
                await handlerGate.Task;
                return new PoolEmpty();
            });
            handlers.Handle("test.throws", empty, empty, (_, _, _) => throw new InvalidOperationException("secret detail"));
            handlers.Handle("test.coded", empty, empty, (_, _, _) => throw new PoolCallException("custom_code", "custom message", new Dictionary<string, string> { ["a"] = "b" }));
            handlers.Handle("test.instance.count", PoolPluginJson.Default.InstanceRef, empty, (_, _, _) =>
            {
                seenOnPool += "x";
                return Task.FromResult(new PoolEmpty());
            });
            handlers.Handle("test.host.emit", PoolPluginJson.Default.InstanceRef, empty, async (request, context, token) =>
            {
                var binding = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
                await cluster.Host.CallAsync("host.probe", request, PoolPluginJson.Default.InstanceRef, empty, new PoolCallOptions(Route: new PoolRoute.Binding(binding)), token);
                return new PoolEmpty();
            });
            handlers.Handle("test.host.burst", PoolPluginJson.Default.InstanceRef, empty, async (request, context, token) =>
            {
                var binding = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
                var options = new PoolCallOptions(Lane: PoolOwners.Lane(binding), Route: new PoolRoute.Binding(binding));
                var sent = Enumerable.Range(0, 1000)
                    .Select(index => cluster.Host.CallAsync("host.number", new Numbered(request.InstanceId, index), EnvelopeTestJson.Default.Numbered, empty, options, token))
                    .ToList();
                await Task.WhenAll(sent);
                return new PoolEmpty();
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in replicas)
        {
            replica.Observer.Dispose();
        }

        await cluster.DisposeAsync();
    }

    [Fact]
    public async Task A_capability_call_reaches_the_instance_its_binding_names_from_either_backend_client()
    {
        var instance = Guid.NewGuid();
        var first = await BackendAsync("replica-a");
        var second = await BackendAsync("replica-b");
        var bindingA = first.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        var bindingB = second.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);

        var fromFirst = await Probe(first, bindingA, instance);
        var fromSecond = await Probe(second, bindingB, instance);

        fromFirst.Build.Should().Be($"{bindingA.BindingId:N}|{instance:N}|{instance:N}");
        fromSecond.Build.Should().Be($"{bindingB.BindingId:N}|{instance:N}|{instance:N}");
    }

    [Fact]
    public async Task Two_calls_for_one_instance_from_two_clients_reach_one_activation_and_two_instances_reach_two()
    {
        var first = await BackendAsync("replica-a");
        var second = await BackendAsync("replica-b");
        var one = Guid.NewGuid();
        var other = Guid.NewGuid();
        var bindingOneA = first.Bind(PooledBindingKind.Instance, "fixture.plugin", one);
        var bindingOneB = second.Bind(PooledBindingKind.Instance, "fixture.plugin", one);
        var bindingOther = first.Bind(PooledBindingKind.Instance, "fixture.plugin", other);

        var ones = await Task.WhenAll(Probe(first, bindingOneA, one), Probe(second, bindingOneB, one), Probe(first, bindingOther, other));

        ones.Select(answer => answer.Build.Split('|')[1]).Should().Equal($"{one:N}", $"{one:N}", $"{other:N}");
    }

    [Fact]
    public async Task A_call_whose_payload_names_another_instance_than_the_binding_is_refused_and_no_handler_runs()
    {
        var replica = await BackendAsync("replica-a");
        var bound = Guid.NewGuid();
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", bound);

        var call = () => Probe(replica, binding, Guid.NewGuid(), "test.instance.count");

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        seenOnPool.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scope_that_was_never_opened_answers_every_call_as_not_running_and_an_opened_one_serves_its_binding_only()
    {
        var replica = await BackendAsync("replica-a");
        var subject = Guid.NewGuid();
        var binding = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);
        var key = ScopeKeys.Of("Fixture.Plugin", binding.BindingId);

        var beforeOpen = () => ScopeProbe(replica, binding);
        (await beforeOpen.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);

        await replica.Client.GetGrain<ITypeScopeGrain>(key).Open(new ScopeOpen(binding.BindingId, ScopeKind.Run, replica.ReplicaId, ReadOnlyMemory<byte>.Empty, subject, false));
        var answer = await ScopeProbe(replica, binding);
        answer.Build.Should().Be($"{binding.BindingId:N}|{subject:N}|fixture.plugin");

        var other = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);
        var staleBinding = () => ScopeProbe(replica, other);
        (await staleBinding.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);

        await replica.Client.GetGrain<ITypeScopeGrain>(key).Close(binding.BindingId);
        var afterClose = () => ScopeProbe(replica, binding);
        (await afterClose.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task An_unknown_target_a_failing_handler_and_a_coded_fault_each_come_back_as_the_exception_the_session_raised()
    {
        var replica = await BackendAsync("replica-a");
        var instance = Guid.NewGuid();
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        var caller = replica.Caller();
        var options = new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId));
        var empty = PoolProtocolJson.Default.PoolEmpty;

        var unknown = () => caller.CallAsync("test.nothing", new PoolEmpty(), empty, empty, options, CancellationToken.None);
        var failing = () => caller.CallAsync("test.throws", new PoolEmpty(), empty, empty, options, CancellationToken.None);
        var coded = () => caller.CallAsync("test.coded", new PoolEmpty(), empty, empty, options, CancellationToken.None);

        (await unknown.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.TargetUnknown);
        var failed = (await failing.Should().ThrowAsync<PoolCallException>()).Which;
        failed.Code.Should().Be(PoolCallCodes.HandlerFailed);
        failed.Message.Should().NotContain("secret detail");
        var carried = (await coded.Should().ThrowAsync<PoolCallException>()).Which;
        carried.Code.Should().Be("custom_code");
        carried.Data.Should().Equal(new Dictionary<string, string> { ["a"] = "b" });
    }

    [Fact]
    public async Task A_host_call_from_the_grain_reaches_the_observer_of_the_replica_that_issued_the_binding_with_the_binding_checks_applied()
    {
        var instance = Guid.NewGuid();
        var first = await BackendAsync("replica-a");
        var second = await BackendAsync("replica-b");
        var bindingA = first.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        var bindingB = second.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        cluster.Runtime.Homes.Remember(bindingA.BindingId, "replica-a");
        cluster.Runtime.Homes.Remember(bindingB.BindingId, "replica-b");

        await Drive(second, bindingB, instance, "test.host.emit");
        await Drive(first, bindingA, instance, "test.host.emit");

        hostCalls.Should().Equal([("replica-b", bindingB.BindingId), ("replica-a", bindingA.BindingId)]);
    }

    [Fact]
    public async Task A_host_call_with_a_home_hint_reaches_the_hinted_replica_whatever_home_the_pool_holds_for_its_binding()
    {
        var instance = Guid.NewGuid();
        var issuer = await BackendAsync("replica-a");
        var viewer = await BackendAsync("replica-b");
        var instanceBinding = issuer.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        var viewerBinding = viewer.Bind(PooledBindingKind.Viewer, "fixture.plugin", instance);
        cluster.Runtime.Homes.Remember(instanceBinding.BindingId, "replica-a");

        await cluster.Host.CallAsync(
            "host.view", new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(Route: new PoolRoute.Binding(viewerBinding.BindingId, "replica-b")), CancellationToken.None).WaitAsync(Guard);

        hostCalls.Should().Equal([("replica-b", viewerBinding.BindingId)]);
    }

    [Fact]
    public async Task A_host_call_with_a_home_hint_that_names_no_registered_replica_is_a_session_that_ended_and_does_not_fall_back_to_the_home_of_its_binding()
    {
        var instance = Guid.NewGuid();
        var issuer = await BackendAsync("replica-a");
        var binding = issuer.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        cluster.Runtime.Homes.Remember(binding.BindingId, "replica-a");

        var call = () => cluster.Host.CallAsync(
            "host.probe", new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId, "replica-gone")), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        hostCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_call_whose_binding_the_home_did_not_issue_is_refused_as_today()
    {
        var instance = Guid.NewGuid();
        var first = await BackendAsync("replica-a");
        var second = await BackendAsync("replica-b");
        var bindingB = second.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        cluster.Runtime.Homes.Remember(bindingB.BindingId, "replica-a");

        var call = () => Drive(second, bindingB, instance, "test.host.emit");

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        hostCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_call_for_another_subject_than_its_binding_is_refused_as_today()
    {
        var instance = Guid.NewGuid();
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        cluster.Runtime.Homes.Remember(binding.BindingId, "replica-a");
        var other = Guid.NewGuid();

        var call = () => cluster.Host.CallAsync("host.probe", new InstanceRef(other), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        hostCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_call_when_no_observer_is_registered_is_a_session_that_ended()
    {
        var call = () => cluster.Host.CallAsync("host.probe", new InstanceRef(Guid.NewGuid()), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_thousand_host_calls_of_one_lane_reach_the_observer_in_the_order_the_grain_made_them()
    {
        var instance = Guid.NewGuid();
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        cluster.Runtime.Homes.Remember(binding.BindingId, "replica-a");

        await Drive(replica, binding, instance, "test.host.burst");

        numbered.Select(entry => entry.Index).Should().Equal(Enumerable.Range(0, 1000));
    }

    [Fact]
    public async Task A_grain_method_without_the_long_timeout_is_cut_at_the_default_and_an_envelope_call_is_not()
    {
        BlockingProbeGate.Signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var instance = Guid.NewGuid();
        var replica = await BackendAsync("replica-a", messagingClock);
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        var control = replica.Client.GetGrain<IBlockingProbeGrain>("control").Block();
        var envelope = Blocked(replica, binding, instance, null);
        await handlerEntered.Task.WaitAsync(Guard);

        messagingClock.Advance(TimeSpan.FromSeconds(31));

        await ((Func<Task>)(() => control.WaitAsync(Guard))).Should().ThrowAsync<TimeoutException>();
        var second = replica.Client.GetGrain<IBlockingProbeGrain>("second").Block();
        messagingClock.Advance(TimeSpan.FromSeconds(31));
        await ((Func<Task>)(() => second.WaitAsync(Guard))).Should().ThrowAsync<TimeoutException>();
        envelope.IsCompleted.Should().BeFalse();
        handlerGate.SetResult();
        await envelope;
        BlockingProbeGate.Signal.SetResult();
    }

    [Fact]
    public async Task An_envelope_call_that_overruns_its_deadline_is_cut_at_the_deadline_on_the_clock_of_its_caller()
    {
        var instance = Guid.NewGuid();
        var replica = await BackendAsync("replica-a", messagingClock);
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);
        var call = Blocked(replica, binding, instance, TimeSpan.FromSeconds(5));
        await handlerEntered.Task.WaitAsync(Guard);

        messagingClock.Advance(TimeSpan.FromSeconds(6));

        (await ((Func<Task>)(() => call)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        handlerGate.SetResult();
    }

    [Fact]
    public async Task Host_calls_of_different_lanes_reach_one_observer_while_an_earlier_one_is_still_running()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver(async (call, _) =>
        {
            if (JsonDocument.Parse(call.Payload).RootElement.GetProperty("index").GetInt32() == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }

            return new CallResult.Ok(Encoding.UTF8.GetBytes("{}"));
        });
        var client = await cluster.ClientAsync();
        var reference = client.CreateObjectReference<IPoolHostObserver>(observer);
        await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration("replica-lane", null, reference)).WaitAsync(Guard);
        var binding = Guid.NewGuid();
        cluster.Runtime.Homes.Remember(binding, "replica-lane");
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var first = cluster.Host.CallAsync("host.x", new Numbered(Guid.NewGuid(), 1), EnvelopeTestJson.Default.Numbered, empty, new PoolCallOptions(Lane: "one", Route: new PoolRoute.Binding(binding)), CancellationToken.None);
        await entered.Task.WaitAsync(Guard);

        await cluster.Host.CallAsync("host.x", new Numbered(Guid.NewGuid(), 2), EnvelopeTestJson.Default.Numbered, empty, new PoolCallOptions(Lane: "two", Route: new PoolRoute.Binding(binding)), CancellationToken.None).WaitAsync(Guard);

        first.IsCompleted.Should().BeFalse();
        release.SetResult();
        await first.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_signal_to_a_viewer_replica_that_hangs_does_not_hold_up_the_ordered_host_calls_of_the_instance()
    {
        const string Signal = "host.camera.signal";
        var instance = Guid.NewGuid();
        var viewerBinding = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewer = new ScriptedObserver(async (call, _) =>
        {
            if (call.Target == Signal)
            {
                entered.TrySetResult();
                await release.Task;
            }

            return new CallResult.Ok(Encoding.UTF8.GetBytes("{}"));
        });
        var client = await cluster.ClientAsync();
        await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration("replica-viewer", null, client.CreateObjectReference<IPoolHostObserver>(viewer))).WaitAsync(Guard);
        var calls = new HostCalls(new HostCallIdentity(instance, Guid.NewGuid(), "owner", true), cluster.Host);
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var ask = PoolPluginJson.Default.InstanceRef;

        var parked = calls.OrderedAsync(Signal, new InstanceRef(instance), ask, empty, new PoolRoute.Binding(viewerBinding, "replica-viewer"), CancellationToken.None);
        await entered.Task.WaitAsync(Guard);
        await calls.OrderedAsync("host.device-event", new InstanceRef(instance), ask, empty, CancellationToken.None).WaitAsync(Guard);

        parked.IsCompleted.Should().BeFalse();
        viewer.Calls.Select(call => (call.Target, call.Binding)).Should().Equal((Signal, viewerBinding), ("host.device-event", null));
        release.SetResult();
        await parked.WaitAsync(Guard);
    }

    [Fact]
    public async Task Calls_of_an_instance_stay_at_one_replica_and_the_next_one_succeeds_at_the_other_when_that_replica_is_gone()
    {
        var instance = Guid.NewGuid();
        var answered = new List<string>();
        var clients = new Dictionary<string, IClusterClient>();
        var observers = new List<ScriptedObserver>();
        foreach (var id in new[] { "replica-one", "replica-two" })
        {
            var observer = new ScriptedObserver((_, _) =>
            {
                answered.Add(id);
                return Task.FromResult<CallResult>(new CallResult.Ok(Encoding.UTF8.GetBytes("{}")));
            });
            observers.Add(observer);
            var client = await cluster.ClientAsync();
            clients[id] = client;
            await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration(id, null, client.CreateObjectReference<IPoolHostObserver>(observer))).WaitAsync(Guard);
        }

        var calls = new HostCalls(new HostCallIdentity(instance, Guid.NewGuid(), "owner", true), cluster.Host);
        Task Report() => calls.OrderedAsync("host.device-event", new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None).WaitAsync(Guard);

        await Report();
        await Report();
        var home = answered[0];
        await cluster.StopClientAsync(clients[home]);
        await Report();

        answered.Take(2).Should().Equal(home, home);
        answered.Skip(2).Should().ContainSingle().Which.Should().NotBe(home);
        GC.KeepAlive(observers);
    }

    [Fact]
    public async Task A_host_call_that_overran_its_deadline_holds_its_lane_until_the_observer_has_finished_it()
    {
        var events = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver(async (call, token) =>
        {
            var index = JsonDocument.Parse(call.Payload).RootElement.GetProperty("index").GetInt32();
            lock (events)
            {
                events.Add($"start-{index}");
            }

            if (index == 1)
            {
                entered.TrySetResult();
                token.Register(() => cancelled.TrySetResult());
                await release.Task;
            }

            lock (events)
            {
                events.Add($"end-{index}");
            }

            return new CallResult.Ok(Encoding.UTF8.GetBytes("{}"));
        });
        var client = await cluster.ClientAsync();
        var reference = client.CreateObjectReference<IPoolHostObserver>(observer);
        await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration("replica-lane", null, reference)).WaitAsync(Guard);
        var binding = Guid.NewGuid();
        cluster.Runtime.Homes.Remember(binding, "replica-lane");
        var instance = Guid.NewGuid();
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var overrun = cluster.Host.CallAsync("host.x", new Numbered(instance, 1), EnvelopeTestJson.Default.Numbered, empty, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(5), Lane: "lane", Route: new PoolRoute.Binding(binding)), CancellationToken.None);
        var next = cluster.Host.CallAsync("host.x", new Numbered(instance, 2), EnvelopeTestJson.Default.Numbered, empty, new PoolCallOptions(Lane: "lane", Route: new PoolRoute.Binding(binding)), CancellationToken.None);
        await entered.Task.WaitAsync(Guard);

        hostClock.Advance(TimeSpan.FromSeconds(6));
        (await ((Func<Task>)(() => overrun)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        await cancelled.Task.WaitAsync(Guard);

        observer.Calls.Should().HaveCount(1);
        release.SetResult();
        await next.WaitAsync(Guard);
        events.Should().Equal("start-1", "end-1", "start-2", "end-2");
    }

    [Fact]
    public async Task A_closed_scope_forgets_its_home_and_a_close_naming_another_binding_changes_nothing()
    {
        var replica = await BackendAsync("replica-a");
        var grain = replica.Client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of("Fixture.Plugin", Guid.NewGuid()));
        var held = Guid.NewGuid();

        await grain.Open(new ScopeOpen(held, ScopeKind.Run, "replica-a", ReadOnlyMemory<byte>.Empty, Guid.NewGuid(), false));
        await grain.Close(Guid.NewGuid());
        cluster.Runtime.Homes.HomeOf(held).Should().Be("replica-a");
        await grain.Close(held);

        cluster.Runtime.Homes.HomeOf(held).Should().BeNull();
    }

    [Fact]
    public async Task A_registry_that_was_just_activated_says_that_its_list_is_not_complete_and_an_unregistered_replica_is_gone_at_once_read_through_the_silo()
    {
        await BackendAsync("replica-b");
        var second = await BackendAsync("replica-a");
        var observers = new RegistryHostObservers(second.Client, EnvelopeCluster.PoolId);

        var before = await observers.LiveAsync(CancellationToken.None).WaitAsync(Guard);
        await second.Client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Unregister("replica-b").WaitAsync(Guard);
        var after = await observers.LiveAsync(CancellationToken.None).WaitAsync(Guard);

        before.Complete.Should().BeFalse();
        before.Replicas.Select(replica => replica.ReplicaId).Should().Equal("replica-a", "replica-b");
        after.Replicas.Select(replica => replica.ReplicaId).Should().Equal("replica-a");
    }

    [Fact]
    public async Task The_live_list_carries_a_callable_observer_and_the_proxy_address_from_the_silo_to_a_client()
    {
        await BackendAsync("replica-b");
        var reader = await BackendAsync("replica-a");
        var instance = Guid.NewGuid();
        var registry = reader.Client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId);
        var answering = new ScriptedObserver((call, _) => Task.FromResult<CallResult>(new CallResult.Ok(call.Payload)));
        await registry.Register(new BackendRegistration("replica-c", "10.0.0.3:1080", reader.Client.CreateObjectReference<IPoolHostObserver>(answering), "third")).WaitAsync(Guard);

        var live = await registry.Live().WaitAsync(Guard);

        live.Complete.Should().BeFalse();
        live.Replicas.Select(replica => replica.ReplicaId).Should().Equal("replica-a", "replica-b", "replica-c");
        var third = live.Replicas[2];
        third.EgressProxyAddress.Should().Be("10.0.0.3:1080");
        third.Incarnation.Should().Be("third");
        var answer = await third.Observer.HostCall(new HostCall(null, "host.probe", instance.ToByteArray(), null, null)).WaitAsync(Guard);
        answer.Should().BeOfType<CallResult.Ok>().Which.Payload.ToArray().Should().Equal(instance.ToByteArray());
        GC.KeepAlive(answering);
    }

    [Fact]
    public async Task A_host_call_to_a_backend_whose_lost_connection_the_silo_has_noticed_ends_without_waiting_for_its_deadline()
    {
        var replica = await BackendAsync("replica-a");
        var registry = replica.Client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId);
        (await registry.Live().WaitAsync(Guard)).Replicas.Should().ContainSingle(live => live.ReplicaId == "replica-a");
        await cluster.KillClientAsync(replica.Client).WaitAsync(Guard);

        var call = () => ProbeReplica("replica-a").WaitAsync(Guard);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_host_call_that_a_backend_received_before_it_was_cut_off_ends_at_its_deadline()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unanswered = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ScriptedObserver((_, _) =>
        {
            entered.TrySetResult();
            return unanswered.Task;
        });
        var client = await cluster.ClientAsync();
        var reference = client.CreateObjectReference<IPoolHostObserver>(observer);
        await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration("replica-a", null, reference)).WaitAsync(Guard);
        var call = ProbeReplica("replica-a");
        await entered.Task.WaitAsync(Guard);
        await cluster.KillClientAsync(client).WaitAsync(Guard);

        hostClock.Advance(PoolDeadlines.Call);

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        GC.KeepAlive(observer);
    }

    private Task ProbeReplica(string replicaId) =>
        cluster.Host.CallAsync("host.probe", new InstanceRef(Guid.NewGuid()), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(PoolDeadlines.Call, Route: new PoolRoute.Replica(replicaId)), CancellationToken.None);

    private Task<PoolPingResponse> Probe(BackendReplica replica, PooledBinding binding, Guid instance, string target = "test.instance.probe") =>
        replica.Caller().CallAsync(target, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPingJson.Default.PoolPingResponse, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None).WaitAsync(Guard);

    private Task Drive(BackendReplica replica, PooledBinding binding, Guid instance, string target) =>
        replica.Caller().CallAsync(target, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None).WaitAsync(Guard);

    private Task Blocked(BackendReplica replica, PooledBinding binding, Guid instance, TimeSpan? deadline) =>
        replica.Caller(messagingClock).CallAsync("test.blocked", new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: deadline, Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None);

    private Task<PoolPingResponse> ScopeProbe(BackendReplica replica, PooledBinding binding) =>
        replica.Caller().CallAsync("test.scope.probe", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolPingJson.Default.PoolPingResponse, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None).WaitAsync(Guard);

    private async Task<BackendReplica> BackendAsync(string replicaId, TimeProvider? clock = null)
    {
        var client = await cluster.ClientAsync(clock);
        var bindings = new PooledBindings();
        var endpoints = new ProbeEndpoints(NamedBindings.Only(bindings), replicaId, hostCalls, numbered);
        var observer = new PoolHostObserver(PoolReplicaId.New(), [endpoints], TimeProvider.System, NullLogger.Instance);
        var replica = new BackendReplica(client, replicaId, bindings, observer);
        replicas.Add(replica);
        var reference = client.CreateObjectReference<IPoolHostObserver>(observer);
        await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration(replicaId, null, reference)).WaitAsync(Guard);
        return replica;
    }

    private sealed class ProbeEndpoints(HostEndpoints endpoints, string replicaId, List<(string Replica, Guid Binding)> hostCalls, List<(string Replica, int Index)> numbered) : IPoolHostEndpoints
    {
        public void Register(IPoolHandlers session, PoolReplicaId replica)
        {
            endpoints.Handle(session, replica, "host.probe", PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, (binding, _, _) =>
            {
                lock (hostCalls)
                {
                    hostCalls.Add((replicaId, binding.BindingId));
                }

                return Task.FromResult(new PoolEmpty());
            });
            endpoints.Handle(session, replica, "host.view", PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, (binding, _, _) =>
            {
                lock (hostCalls)
                {
                    hostCalls.Add((replicaId, binding.BindingId));
                }

                return Task.FromResult(new PoolEmpty());
            }, BindingKinds.Viewer);
            endpoints.Handle(session, replica, "host.number", EnvelopeTestJson.Default.Numbered, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, async (_, request, _) =>
            {
                await Task.Yield();
                lock (numbered)
                {
                    numbered.Add((replicaId, request.Index));
                }

                return new PoolEmpty();
            });
        }
    }
}
