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

    private PooledBinding Bind(PoolReplicaId replicaId)
    {
        var binding = new PooledBinding(PooledBindingKind.Instance, Type, instance, replicaId, Substitute.For<IPluginHostServices>());
        bindings.Bind(binding);
        return binding;
    }
}
