using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SpecReleaseTests
{
    private const string Type = "fixture.plugin";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly Guid instance = Guid.NewGuid();
    private readonly IWorkloadDeviceIngestionResolver ingestion = Substitute.For<IWorkloadDeviceIngestionResolver>();
    private readonly PooledBindings bindings = new();
    private readonly PoolHostObservers observers = new(() => [], "replica-a", TimeProvider.System, NullLoggerFactory.Instance);
    private readonly PooledInstanceSpecs specs;

    public SpecReleaseTests()
    {
        var manager = SupervisionManagers.Build(
            TestPluginRuntimeRecords.Create(),
            scopes: new ServiceCollection().AddSingleton(ingestion).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-a");
        specs = new PooledInstanceSpecs(() => manager, Substitute.For<IInstanceSpecRows>(), bindings, () => observers, () => Substitute.For<IPoolAssignments>(), replica, Substitute.For<IPooledTypeJudge>(), NullLogger<PooledInstanceSpecs>.Instance);
    }

    [Fact]
    public async Task The_release_of_the_current_binding_of_an_instance_retires_its_workload_ingestion()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        var binding = Bind(replicaId);

        await specs.ReleaseAsync(new InstanceReleaseRequest(instance, binding.BindingId), replicaId);

        await ingestion.Received(1).RetirePluginInstanceAsync(instance, false);
    }

    [Fact]
    public async Task The_release_of_a_binding_a_newer_one_replaced_retires_nothing()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        var replaced = Bind(replicaId);
        Bind(replicaId);

        await specs.ReleaseAsync(new InstanceReleaseRequest(instance, replaced.BindingId), replicaId);

        await ingestion.DidNotReceiveWithAnyArgs().RetirePluginInstanceAsync(default, default);
        bindings.FindInstance(instance, replicaId).Should().NotBeNull("the newer binding stands");
    }

    [Fact]
    public async Task Releasing_every_binding_of_a_lost_pool_ends_the_instance_bindings_of_its_observer_and_retires_their_ingestion_and_leaves_other_replicas_alone()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        var elsewhere = observers.For("pool-b").ReplicaId;
        var other = Guid.NewGuid();
        var first = Bind(replicaId);
        var second = Bind(replicaId, other);
        var standing = Bind(elsewhere, Guid.NewGuid());

        await specs.ReleaseAllAsync(replicaId);

        first.Ended.IsCancellationRequested.Should().BeTrue();
        second.Ended.IsCancellationRequested.Should().BeTrue();
        standing.Ended.IsCancellationRequested.Should().BeFalse();
        await ingestion.Received(1).RetirePluginInstanceAsync(instance, false);
        await ingestion.Received(1).RetirePluginInstanceAsync(other, false);
    }

    [Fact]
    public async Task Releasing_every_binding_of_a_lost_pool_also_ends_the_viewer_bindings_of_its_observer_and_a_release_names_no_viewer_binding()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        var elsewhere = observers.For("pool-b").ReplicaId;
        var viewer = new PooledBinding(PooledBindingKind.Viewer, Type, instance, replicaId, Substitute.For<IPluginHostServices>());
        var standing = new PooledBinding(PooledBindingKind.Viewer, Type, instance, elsewhere, Substitute.For<IPluginHostServices>());
        bindings.Bind(viewer);
        bindings.Bind(standing);

        await specs.ReleaseAsync(new InstanceReleaseRequest(instance, viewer.BindingId), replicaId);
        var untouched = viewer.Ended.IsCancellationRequested;
        await specs.ReleaseAllAsync(replicaId);

        untouched.Should().BeFalse("a release names an instance binding only");
        viewer.Ended.IsCancellationRequested.Should().BeTrue();
        standing.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_binding_a_newer_one_replaced_releases_its_host_services_and_its_event_sink_once_and_the_newer_one_keeps_its_own()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        var replaced = Held(replicaId, out var replacedHost, out var replacedSink);
        var newer = Held(replicaId, out var newerHost, out var newerSink);

        await replacedHost.Disposed.WaitAsync(Guard);
        await replacedSink.Disposed.WaitAsync(Guard);
        await specs.ReleaseAsync(new InstanceReleaseRequest(instance, replaced.BindingId), replicaId);

        replacedHost.Calls.Should().Be(1);
        replacedSink.Calls.Should().Be(1);
        newerHost.Calls.Should().Be(0);
        newerSink.Calls.Should().Be(0);
        newer.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_binding_that_ends_without_a_release_because_its_pool_session_was_lost_releases_its_host_services_and_its_event_sink()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        Held(replicaId, out var host, out var sink);

        bindings.UnbindReplica(replicaId);

        await host.Disposed.WaitAsync(Guard);
        await sink.Disposed.WaitAsync(Guard);
    }

    [Fact]
    public async Task The_release_of_a_held_binding_disposes_its_host_services_and_its_event_sink_before_it_answers_and_only_once()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        var binding = Held(replicaId, out var host, out var sink);

        await specs.ReleaseAsync(new InstanceReleaseRequest(instance, binding.BindingId), replicaId);

        host.Calls.Should().Be(1);
        sink.Calls.Should().Be(1);
    }

    [Fact]
    public async Task The_release_of_a_binding_nothing_holds_resources_for_disposes_nothing_because_the_owner_of_the_resources_is_the_hold()
    {
        var replicaId = observers.For("pool-a").ReplicaId;
        var services = Substitute.For([typeof(IPluginHostServices), typeof(IAsyncDisposable)], []);
        var binding = new PooledBinding(PooledBindingKind.Instance, Type, instance, replicaId, (IPluginHostServices)services);
        bindings.Bind(binding);

        await specs.ReleaseAsync(new InstanceReleaseRequest(instance, binding.BindingId), replicaId);

        await ((IAsyncDisposable)services).DidNotReceive().DisposeAsync();
    }

    private PooledBinding Held(PoolReplicaId replicaId, out Disposal host, out Disposal sink)
    {
        var hostDisposal = new Disposal();
        var sinkDisposal = new Disposal();
        host = hostDisposal;
        sink = sinkDisposal;
        var services = Substitute.For([typeof(IPluginHostServices), typeof(IAsyncDisposable)], []);
        ((IAsyncDisposable)services).DisposeAsync().Returns(_ => hostDisposal.Dispose());
        var binding = new PooledBinding(PooledBindingKind.Instance, Type, instance, replicaId, (IPluginHostServices)services);
        bindings.Bind(binding);
        var events = Substitute.For<IAsyncDisposable>();
        events.DisposeAsync().Returns(_ => sinkDisposal.Dispose());
        specs.Hold(binding, (IPluginHostServices)services, events);
        return binding;
    }

    internal sealed class Disposal
    {
        private readonly TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Task Disposed => signal.Task;

        public ValueTask Dispose()
        {
            Interlocked.Increment(ref calls);
            signal.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private PooledBinding Bind(PoolReplicaId replicaId, Guid? instanceId = null)
    {
        var binding = new PooledBinding(PooledBindingKind.Instance, Type, instanceId ?? instance, replicaId, Substitute.For<IPluginHostServices>());
        bindings.Bind(binding);
        return binding;
    }
}
