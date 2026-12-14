using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolHostRefusalsForTypeTests
{
    private const string Garage = "garage";
    private const string PooledType = "pool-fixture";
    private const string BlocksOnlyType = "blocks-only";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never();
    private readonly IPoolHostTable table = Substitute.For<IPoolHostTable>();

    [Theory]
    [InlineData(PooledType)]
    [InlineData(BlocksOnlyType)]
    public async Task A_placed_type_whose_pool_is_hosted_elsewhere_is_refused_naming_the_type_and_the_host(string typeId)
    {
        rule.Placing(typeId, Garage).HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Garage, "reeve-1")]));

        var refusal = await Refusals().ForTypeAsync(typeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Be(
            $"The plugin type '{typeId}' runs in the pool '{Garage}', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");
    }

    [Fact]
    public async Task A_placed_type_whose_pool_this_replica_hosts_is_not_refused_and_the_table_is_not_read()
    {
        rule.Placing(BlocksOnlyType, Garage);

        var refusal = await Refusals().ForTypeAsync(BlocksOnlyType, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task An_unplaced_type_is_never_refused()
    {
        rule.HostedElsewhere(PoolIds.Default, Garage);

        var refusal = await Refusals().ForTypeAsync(BlocksOnlyType, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    private PoolHostRefusals Refusals() =>
        new(rule, () => table, Substitute.For<IClusterGenerations>(), new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>()));

    private static PoolHost HostOf(string poolId, string replicaId) =>
        new(poolId, replicaId, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, "build-1", []);
}
