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

        scopeHost.Opened.Should().ContainSingle().Which.Should().Equal(Opening);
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
    public async Task A_scope_that_is_opened_again_closes_the_scope_of_the_binding_it_held()
    {
        var replica = await BackendAsync("replica-a");
        var subject = Guid.NewGuid();
        var first = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);
        var second = replica.Bind(PooledBindingKind.Type, "Fixture.Plugin", subject);

        await replica.Caller().OpenScopeAsync(first, Open(first, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        await replica.Caller().OpenScopeAsync(second, Open(second, "replica-a"), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(Guard);
        var stale = () => Probe(replica, first);

        scopeHost.Closed.Should().Equal(first.BindingId);
        (await stale.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await Probe(replica, second)).Build.Should().StartWith($"{second.BindingId:N}");
    }

    private static void RegisterScopeTargets(PoolHandlerRegistry handlers) =>
        handlers.Handle("test.scope.probe", PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, (_, context, _) =>
            Task.FromResult(new PoolPingResponse(1, $"{context.Meta[PoolRequestMeta.Binding]}|{context.Meta[PoolRequestMeta.Subject]}|{context.Meta[PoolRequestMeta.Type]}")));

    private static ScopeOpen Open(PooledBinding binding, string home) => new(binding.BindingId, ScopeKind.Flow, home, Opening);

    private Task<PoolPingResponse> Probe(BackendReplica replica, PooledBinding binding) =>
        replica.Caller().CallAsync("test.scope.probe", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, new PoolCallOptions(Route: new PoolRoute.Binding(binding.BindingId)), CancellationToken.None).WaitAsync(Guard);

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

    private sealed class RecordingScopeHost : IScopeHost
    {
        private readonly Lock gate = new();
        private readonly List<byte[]> opened = [];
        private readonly List<Guid> closed = [];
        private PoolCallException? refusal;

        public IReadOnlyList<byte[]> Opened
        {
            get
            {
                lock (gate)
                {
                    return [.. opened];
                }
            }
        }

        public IReadOnlyList<Guid> Closed
        {
            get
            {
                lock (gate)
                {
                    return [.. closed];
                }
            }
        }

        public void RefuseWith(PoolCallException exception)
        {
            lock (gate)
            {
                refusal = exception;
            }
        }

        public Task OpenAsync(ReadOnlyMemory<byte> opening, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (refusal is { } refused)
                {
                    throw refused;
                }

                opened.Add(opening.ToArray());
            }

            return Task.CompletedTask;
        }

        public Task CloseAsync(Guid bindingId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                closed.Add(bindingId);
            }

            return Task.CompletedTask;
        }
    }
}
