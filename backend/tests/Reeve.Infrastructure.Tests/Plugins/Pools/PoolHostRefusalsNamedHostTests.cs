using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolHostRefusalsNamedHostTests
{
    private const string Garage = "garage";
    private const string TypeId = "pool-fixture";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never().HostedElsewhere(Garage);
    private readonly IPoolHostTable table = Substitute.For<IPoolHostTable>();
    private readonly ReplicaProcessIdentity process = new(Identity());

    [Fact]
    public async Task A_pool_a_host_of_another_process_has_is_a_refusal_that_names_another_host()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Guid.NewGuid())]));

        var refusal = await ForTypeAsync();

        refusal!.NamesOtherHost.Should().BeTrue();
    }

    [Fact]
    public async Task A_host_entry_that_names_this_process_is_not_another_host()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(process.Local.ProcessId)]));

        (await ForTypeAsync())!.NamesOtherHost.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_entry_that_names_this_replica_under_another_process_is_not_another_host()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Guid.NewGuid()) with { HostReplicaId = process.Local.ReplicaId }]));

        (await ForTypeAsync())!.NamesOtherHost.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_without_a_process_a_pool_without_a_host_and_a_table_that_is_not_known_name_no_other_host()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(null)]), PoolHosts.Of([]), PoolHosts.NotKnown);

        (await ForTypeAsync())!.NamesOtherHost.Should().BeFalse();
        (await ForTypeAsync())!.NamesOtherHost.Should().BeFalse();
        (await ForTypeAsync())!.NamesOtherHost.Should().BeFalse();
    }

    private async Task<PoolHostRefusal?> ForTypeAsync()
    {
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
        return await new PoolHostRefusals(() => registry, rule, () => table, Substitute.For<IClusterGenerations>(), process)
            .ForPooledTypeAsync(TypeId, Garage, CancellationToken.None).WaitAsync(HangGuard);
    }

    private static IReplicaIdentity Identity()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("reeve-0");
        return identity;
    }

    private static PoolHost HostOf(Guid? processId) =>
        new(Garage, "reeve-1", processId, Guid.NewGuid(), DateTimeOffset.UnixEpoch, "build-1", []);
}
