using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class EnvelopeClusterTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowCall = TimeSpan.FromSeconds(2.5);

    private readonly List<(string Replica, Guid Binding)> hostCalls = [];
    private readonly List<(string Replica, int Index)> numbered = [];
    private readonly List<BackendReplica> replicas = [];

    private EnvelopeCluster cluster = null!;
    private string seenOnPool = string.Empty;

    public async ValueTask InitializeAsync() =>
        cluster = await EnvelopeCluster.StartAsync(RegisterInstanceTargets, RegisterScopeTargets, ResponseTimeout);

    private static void RegisterScopeTargets(PoolHandlerRegistry handlers) =>
        handlers.Handle("test.scope.probe", PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, (_, context, _) =>
            Task.FromResult(new PoolPingResponse(1, $"{context.Meta[PoolRequestMeta.Binding]}|{context.Meta[PoolRequestMeta.Subject]}|{context.Meta[PoolRequestMeta.Type]}")));

    private void RegisterInstanceTargets(PoolHandlerRegistry handlers)
    {
        {
            var empty = PoolProtocolJson.Default.PoolEmpty;
            var ping = PoolProtocolJson.Default.PoolPingResponse;
            handlers.Handle("test.instance.probe", PoolPluginJson.Default.InstanceRef, ping, (request, context, _) =>
                Task.FromResult(new PoolPingResponse(1, $"{context.Meta[PoolRequestMeta.Binding]}|{context.Meta[PoolRequestMeta.Subject]:N}|{request.InstanceId:N}")));
            handlers.Handle("test.slow", PoolPluginJson.Default.InstanceRef, empty, async (_, _, token) =>
            {
                await Task.Delay(SlowCall, token);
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
                await cluster.Host.CallAsync("host.probe", request, PoolPluginJson.Default.InstanceRef, empty, new PoolCallOptions(Binding: binding), token);
                return new PoolEmpty();
            });
            handlers.Handle("test.host.burst", PoolPluginJson.Default.InstanceRef, empty, async (request, context, token) =>
            {
                var binding = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
                var options = new PoolCallOptions(Lane: PoolOwners.Lane(binding), Binding: binding);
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
        var key = ScopeKeys.Of("Fixture.Plugin", subject);

        var beforeOpen = () => ScopeProbe(replica, binding);
        (await beforeOpen.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);

        await replica.Client.GetGrain<ITypeScopeGrain>(key).Open(new ScopeOpen(binding.BindingId, ScopeKind.Run, replica.ReplicaId));
        var answer = await ScopeProbe(replica, binding);
        answer.Build.Should().Be($"{binding.BindingId:N}|{subject:N}|fixture.plugin");

        var other = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);
        var staleBinding = () => ScopeProbe(replica, other);
        (await staleBinding.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);

        await replica.Client.GetGrain<ITypeScopeGrain>(key).Close();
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
        var options = new PoolCallOptions(Binding: binding.BindingId);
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

        var call = () => cluster.Host.CallAsync("host.probe", new InstanceRef(other), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Binding: binding.BindingId), CancellationToken.None);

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
    public async Task An_envelope_call_with_a_deadline_outlives_the_default_response_timeout_of_the_transport()
    {
        var instance = Guid.NewGuid();
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);

        var slow = () => replica.Caller().CallAsync("test.slow", new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromMinutes(1), Binding: binding.BindingId), CancellationToken.None).WaitAsync(Guard);

        await slow.Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_envelope_call_that_overruns_its_deadline_is_cut_at_the_deadline_and_not_at_the_response_timeout()
    {
        var instance = Guid.NewGuid();
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Instance, "fixture.plugin", instance);

        var slow = () => replica.Caller().CallAsync("test.slow", new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: TimeSpan.FromMilliseconds(300), Binding: binding.BindingId), CancellationToken.None).WaitAsync(Guard);

        (await slow.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_scope_that_is_opened_again_with_another_binding_forgets_the_home_of_the_old_one_and_a_closed_scope_forgets_its_home()
    {
        var replica = await BackendAsync("replica-a");
        var grain = replica.Client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of("Fixture.Plugin", Guid.NewGuid()));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await grain.Open(new ScopeOpen(first, ScopeKind.Run, "replica-a"));
        cluster.Runtime.Homes.HomeOf(first).Should().Be("replica-a");
        await grain.Open(new ScopeOpen(second, ScopeKind.Run, "replica-b"));
        cluster.Runtime.Homes.HomeOf(first).Should().BeNull();
        cluster.Runtime.Homes.HomeOf(second).Should().Be("replica-b");
        await grain.Close();

        cluster.Runtime.Homes.HomeOf(second).Should().BeNull();
    }

    private Task<PoolPingResponse> Probe(BackendReplica replica, PooledBinding binding, Guid instance, string target = "test.instance.probe") =>
        replica.Caller().CallAsync(target, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolPingResponse, new PoolCallOptions(Binding: binding.BindingId), CancellationToken.None).WaitAsync(Guard);

    private Task Drive(BackendReplica replica, PooledBinding binding, Guid instance, string target) =>
        replica.Caller().CallAsync(target, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Binding: binding.BindingId), CancellationToken.None).WaitAsync(Guard);

    private Task<PoolPingResponse> ScopeProbe(BackendReplica replica, PooledBinding binding) =>
        replica.Caller().CallAsync("test.scope.probe", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, new PoolCallOptions(Binding: binding.BindingId), CancellationToken.None).WaitAsync(Guard);

    private async Task<BackendReplica> BackendAsync(string replicaId)
    {
        var client = await cluster.ClientAsync();
        var bindings = new PooledBindings();
        var endpoints = new ProbeEndpoints(new HostEndpoints(bindings, NullLogger<HostEndpoints>.Instance), replicaId, hostCalls, numbered);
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
