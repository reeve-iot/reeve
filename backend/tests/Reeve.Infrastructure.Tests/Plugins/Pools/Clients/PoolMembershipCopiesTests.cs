using AwesomeAssertions;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolMembershipCopiesTests : IDisposable
{
    private readonly IPoolMembership stored = Substitute.For<IPoolMembership>();
    private readonly FakeClusterBus bus = new();
    private readonly PoolMembershipCopies copies;

    public PoolMembershipCopiesTests()
    {
        copies = new PoolMembershipCopies(stored, bus);
        stored.ReadAllAsync(default!, default).ReturnsForAnyArgs(_ => Task.FromResult(Table()));
    }

    public void Dispose() => copies.Dispose();

    [Fact]
    public async Task A_membership_that_did_not_change_is_read_once()
    {
        var first = await ReadAsync("garage");
        var second = await ReadAsync("garage");

        second.Should().BeSameAs(first);
        await stored.Received(1).ReadAllAsync("garage", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_change_taken_by_this_replica_is_read_again_and_told_to_the_others()
    {
        await ReadAsync("garage");
        await ReadAsync("attic");

        copies.Changed("garage");

        await ReadAsync("garage");
        await ReadAsync("attic");
        await stored.Received(2).ReadAllAsync("garage", Arg.Any<CancellationToken>());
        await stored.Received(1).ReadAllAsync("attic", Arg.Any<CancellationToken>());
        bus.Published.Should().Equal((ClusterChannels.PoolMembershipChanged, new PoolMembershipChange("garage")));
    }

    [Fact]
    public async Task A_change_taken_by_another_replica_is_read_again()
    {
        await ReadAsync("garage");

        await bus.DeliverAsync(ClusterChannels.PoolMembershipChanged, new PoolMembershipChange("garage"));

        await ReadAsync("garage");
        await stored.Received(2).ReadAllAsync("garage", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task After_a_missed_message_every_membership_is_read_again()
    {
        await ReadAsync("garage");
        await ReadAsync("attic");

        await bus.TriggerReconcileAsync(ClusterChannels.PoolMembershipChanged);

        await ReadAsync("garage");
        await ReadAsync("attic");
        await stored.Received(2).ReadAllAsync("garage", Arg.Any<CancellationToken>());
        await stored.Received(2).ReadAllAsync("attic", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_read_that_a_change_overtook_is_not_kept()
    {
        var overtaken = new TaskCompletionSource<MembershipTableData>();
        stored.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns(_ => overtaken.Task, _ => Task.FromResult(Table()));
        var reading = ReadAsync("garage");

        copies.Changed("garage");
        overtaken.SetResult(Table());
        var old = await reading;

        (await ReadAsync("garage")).Should().NotBeSameAs(old);
    }

    [Fact]
    public async Task A_failed_read_is_not_kept()
    {
        stored.ReadAllAsync("garage", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<MembershipTableData>(new IOException("the database is away")), _ => Task.FromResult(Table()));
        await this.Invoking(_ => ReadAsync("garage")).Should().ThrowAsync<IOException>();

        (await ReadAsync("garage")).Should().NotBeNull();
    }

    private static MembershipTableData Table() => new([], new TableVersion(1, "etag"));

    private Task<MembershipTableData> ReadAsync(string poolId) => copies.ReadAllAsync(poolId, CancellationToken.None);
}
