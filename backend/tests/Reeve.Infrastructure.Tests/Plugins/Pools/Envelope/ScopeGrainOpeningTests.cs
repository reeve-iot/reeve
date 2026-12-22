using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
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

public sealed class ScopeGrainOpeningTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);
    private static readonly byte[] Opening = [7, 8, 9];

    private readonly RecordingScopeHost scopeHost = new();
    private readonly List<BackendReplica> replicas = [];

    private EnvelopeCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await EnvelopeCluster.StartAsync(_ => { }, RegisterScopeTargets, scopes: scopeHost);

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in replicas)
        {
            replica.Observer.Dispose();
        }

        await cluster.DisposeAsync();
    }

    [Fact]
    public async Task A_scope_opened_through_the_grain_is_opened_in_the_pool_with_its_opening_and_serves_its_binding_until_it_is_closed()
    {
        var replica = await BackendAsync("replica-a");
        var subject = Guid.NewGuid();
        var binding = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);

        await replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        var served = await Probe(replica, binding);
        await replica.Caller().CloseScopeAsync(binding, TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        var afterClose = () => Probe(replica, binding);

        scopeHost.Opened.Should().ContainSingle().Which.Opening.Should().Equal(Opening);
        served.Build.Should().Be($"{binding.BindingId:N}|{subject:N}|fixture.plugin");
        scopeHost.Closed.Should().Equal(binding.BindingId);
        (await afterClose.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_scope_the_pool_refuses_to_open_raises_the_pools_code_and_answers_not_running_afterwards()
    {
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", Guid.NewGuid());
        scopeHost.RefuseWith(new PoolCallException(PluginCallCodes.AssemblyNotLoadable, "the build does not load"));

        var open = () => replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        var probe = () => Probe(replica, binding);

        (await open.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        (await probe.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task Two_scopes_of_one_subject_are_independent_and_closing_one_leaves_the_other_serving()
    {
        var replica = await BackendAsync("replica-a");
        var subject = Guid.NewGuid();
        var first = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);
        var second = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);

        await replica.Caller().OpenScopeAsync(first, Open(first, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        await replica.Caller().OpenScopeAsync(second, Open(second, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        await replica.Caller().CloseScopeAsync(first, TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        var closedOne = () => Probe(replica, first);

        scopeHost.Closed.Should().Equal(first.BindingId);
        (await closedOne.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await Probe(replica, second)).Build.Should().Be($"{second.BindingId:N}|{subject:N}|fixture.plugin");
    }

    [Fact]
    public async Task Scopes_of_one_subject_that_open_at_the_same_time_are_all_opened_and_each_is_closed_by_its_own_binding()
    {
        var replica = await BackendAsync("replica-a");
        var subject = Guid.NewGuid();
        var bindings = Enumerable.Range(0, 4).Select(_ => replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject)).ToArray();
        var release = new TaskCompletionSource();
        scopeHost.HoldOpensUntil(release.Task);

        var opening = bindings.Select(binding => replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a"), TimeSpan.FromSeconds(60), CancellationToken.None)).ToArray();
        await AllOpeningInThePool(opening);
        release.SetResult();
        await Task.WhenAll(opening).WaitAsync(Guard);
        foreach (var binding in bindings)
        {
            await replica.Caller().CloseScopeAsync(binding, TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        }

        scopeHost.Opened.Should().HaveCount(bindings.Length);
        scopeHost.Closed.Should().BeEquivalentTo(bindings.Select(binding => binding.BindingId));
    }

    [Fact]
    public async Task A_scope_opened_twice_for_one_binding_refuses_the_second_open()
    {
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", Guid.NewGuid());
        await replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);

        var again = () => replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);

        (await again.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceExists);
        (await Probe(replica, binding)).Build.Should().StartWith($"{binding.BindingId:N}");
    }

    [Fact]
    public async Task A_scope_opened_to_describe_hands_the_pools_description_back()
    {
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", Guid.NewGuid());
        scopeHost.AnswerDescribeWith(new byte[] { 4, 5 });

        var answer = await replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a") with { Describe = true }, TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);

        answer.ToArray().Should().Equal(4, 5);
        scopeHost.Opened.Should().ContainSingle().Which.Describe.Should().BeTrue();
    }

    [Fact]
    public async Task A_scope_whose_home_leaves_the_live_replicas_is_closed_in_the_pool_and_answers_not_running_while_the_scope_of_a_live_home_keeps_serving()
    {
        var departing = await BackendAsync("replica-a");
        var staying = await BackendAsync("replica-b");
        var lost = departing.Bind(PooledBindingKind.Type, "Fixture.Plugin", Guid.NewGuid());
        var kept = staying.Bind(PooledBindingKind.Type, "Fixture.Plugin", Guid.NewGuid());
        await departing.Caller().OpenScopeAsync(lost, Open(lost, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        await staying.Caller().OpenScopeAsync(kept, Open(kept, "replica-b"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        cluster.Runtime.Homes.Settle(new LiveReplicas(true, [new LiveReplica("replica-a", "", null, null!), new LiveReplica("replica-b", "", null, null!)]));

        cluster.Runtime.Homes.Settle(new LiveReplicas(true, [new LiveReplica("replica-b", "", null, null!)]));
        await scopeHost.ClosedAsync().WaitAsync(Guard);
        var afterLoss = () => Probe(departing, lost);

        scopeHost.Closed.Should().Equal(lost.BindingId);
        (await afterLoss.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await Probe(staying, kept)).Build.Should().StartWith($"{kept.BindingId:N}");
    }

    [Fact]
    public async Task A_scope_closed_while_its_open_is_still_running_in_the_pool_is_closed_again_when_the_open_completes_and_the_open_answers_not_running()
    {
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", Guid.NewGuid());
        var release = new TaskCompletionSource();
        scopeHost.HoldOpensUntil(release.Task);
        var opening = replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a"), TimeSpan.FromSeconds(60), CancellationToken.None);
        await AllOpeningInThePool(opening);
        await replica.Caller().CloseScopeAsync(binding, TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);

        release.SetResult();
        var open = () => opening.WaitAsync(Guard);

        (await open.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        scopeHost.Events.Should().Equal($"closed:{binding.BindingId:N}", "opened", $"closed:{binding.BindingId:N}");
    }

    [Fact]
    public async Task An_open_scope_is_not_collected_while_it_is_idle()
    {
        var replica = await BackendAsync("replica-a");
        var binding = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", Guid.NewGuid());
        await replica.Caller().OpenScopeAsync(binding, Open(binding, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);

        await replica.Client.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero).WaitAsync(Guard);

        scopeHost.Closed.Should().BeEmpty();
        (await Probe(replica, binding)).Build.Should().StartWith($"{binding.BindingId:N}");
    }

    private static void RegisterScopeTargets(PoolHandlerRegistry handlers) =>
        handlers.Handle("test.scope.probe", PoolProtocolJson.Default.PoolEmpty, PoolPingJson.Default.PoolPingResponse, (_, context, _) =>
            Task.FromResult(new PoolPingResponse(1, $"{context.Meta[PoolRequestMeta.Binding]}|{context.Meta[PoolRequestMeta.Subject]}|{context.Meta[PoolRequestMeta.Type]}")));

    private static ScopeOpen Open(PooledBinding binding, string home) => new(binding.BindingId, ScopeKind.Flow, home, Opening, binding.SubjectId, false);

    private async Task AllOpeningInThePool(params Task[] opens)
    {
        var firstToEnd = await Task.WhenAny([scopeHost.OpenedAsync(opens.Length), .. opens]).WaitAsync(Guard);
        await firstToEnd;
    }

    private Task<PoolPingResponse> Probe(BackendReplica replica, PooledBinding binding) =>
        replica.Caller().CallAsync("test.scope.probe", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolPingJson.Default.PoolPingResponse, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None).WaitAsync(Guard);

    private async Task<BackendReplica> BackendAsync(string replicaId)
    {
        var client = await cluster.ClientAsync();
        var bindings = new PooledBindings();
        var observer = new PoolHostObserver(PoolReplicaId.New(), [], TimeProvider.System, NullLogger.Instance);
        var replica = new BackendReplica(client, replicaId, bindings, observer);
        replicas.Add(replica);
        var reference = client.CreateObjectReference<IPoolHostObserver>(observer);
        await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration(replicaId, null, reference)).WaitAsync(Guard);
        return replica;
    }
}
