using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolHostRefusalsForTypeTests : IAsyncLifetime
{
    private const string Garage = "garage";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never();
    private readonly IPoolHostTable table = Substitute.For<IPoolHostTable>();
    private PooledRig rig = null!;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        rig.Assignments.Assign(PooledRig.FixtureTypeId, Garage);
    }

    public async ValueTask DisposeAsync() => await rig.DisposeAsync();

    [Fact]
    public async Task A_registered_pooled_type_whose_pool_is_hosted_elsewhere_is_refused_naming_the_type_and_the_host()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Garage, "reeve-1")]));

        var refusal = await Refusals().ForTypeAsync(PooledRig.FixtureTypeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Be(
            $"The plugin type '{PooledRig.FixtureTypeId}' runs in the pool '{Garage}', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");
    }

    [Fact]
    public async Task A_registered_pooled_type_whose_pool_this_replica_hosts_is_not_refused_and_the_table_is_not_read()
    {
        var refusal = await Refusals().ForTypeAsync(PooledRig.FixtureTypeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_type_the_registry_does_not_hold_is_never_refused()
    {
        rule.HostedElsewhere(PoolIds.Default, Garage);

        var refusal = await Refusals().ForTypeAsync("unregistered-type", CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_registered_type_that_does_not_run_in_a_pool_is_never_refused()
    {
        rule.HostedElsewhere(PoolIds.Default, Garage);

        var refusal = await Refusals(new NotPooledFactory()).ForTypeAsync(PooledRig.FixtureTypeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    private PoolHostRefusals Refusals(IPluginFactory? factory = null)
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [PooledRig.FixtureTypeId] = factory ?? rig.Factory },
            new DiscoveryMatcherIndex([]));
        return new PoolHostRefusals(() => registry, rule, () => table, Substitute.For<IClusterGenerations>(), new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>()));
    }

    private static PoolHost HostOf(string poolId, string replicaId) =>
        new(poolId, replicaId, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, "build-1", []);

    private sealed class NotPooledFactory : IPluginFactory
    {
        public string PluginTypeId => PooledRig.FixtureTypeId;
        public string DisplayName => "Not pooled";
        public string Description => "";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReadOnlyList<string> RequestedPermissions => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
    }
}
