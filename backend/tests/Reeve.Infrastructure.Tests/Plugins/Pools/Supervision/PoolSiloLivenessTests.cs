using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolSiloLivenessTests
{
    private const string Pool = "pool-a";

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    private readonly IPoolMembership membership = Substitute.For<IPoolMembership>();

    private IPoolSiloLiveness Liveness() => new PoolSiloLiveness(() => membership, clock);

    private void Table(params MembershipEntry[] entries) =>
        membership.ReadAllAsync(Pool, Arg.Any<CancellationToken>()).Returns(new MembershipTableData(
            [.. entries.Select(entry => Tuple.Create(entry, "etag"))], new TableVersion(1, "v")));

    private MembershipEntry Silo(SiloStatus status, TimeSpan sinceIAmAlive) => new()
    {
        SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11111), 1),
        Status = status,
        StartTime = clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(1),
        IAmAliveTime = clock.GetUtcNow().UtcDateTime - sinceIAmAlive,
    };

    [Fact]
    public async Task An_empty_table_has_no_live_silo()
    {
        Table();

        (await Liveness().AnySiloAliveAsync(Pool, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task An_active_silo_with_a_fresh_i_am_alive_is_alive()
    {
        Table(Silo(SiloStatus.Active, TimeSpan.FromMinutes(1)));

        (await Liveness().AnySiloAliveAsync(Pool, CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData(SiloStatus.ShuttingDown)]
    [InlineData(SiloStatus.Stopping)]
    public async Task A_silo_that_is_leaving_is_alive_because_it_may_still_stop_its_instances(SiloStatus leaving)
    {
        Table(Silo(leaving, TimeSpan.FromMinutes(1)));

        (await Liveness().AnySiloAliveAsync(Pool, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_stale_active_row_and_a_row_that_is_not_active_are_not_alive()
    {
        Table(
            Silo(SiloStatus.Active, PoolSiloLiveness.FreshnessBound + TimeSpan.FromSeconds(1)),
            Silo(SiloStatus.Dead, TimeSpan.FromSeconds(1)),
            Silo(SiloStatus.Joining, TimeSpan.FromSeconds(1)));

        (await Liveness().AnySiloAliveAsync(Pool, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task The_staleness_bound_is_the_one_orleans_applies_to_the_table()
    {
        var orleans = new Orleans.Configuration.ClusterMembershipOptions();
        PoolSiloLiveness.FreshnessBound.Should().Be(orleans.IAmAliveTablePublishTimeout * orleans.NumMissedTableIAmAliveLimit);
        Table(Silo(SiloStatus.Active, PoolSiloLiveness.FreshnessBound));

        (await Liveness().AnySiloAliveAsync(Pool, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_table_that_cannot_be_read_counts_as_alive_because_the_outcome_is_unknown()
    {
        membership.ReadAllAsync(Pool, Arg.Any<CancellationToken>()).Returns<Task<MembershipTableData>>(_ => throw new InvalidOperationException("down"));

        (await Liveness().AnySiloAliveAsync(Pool, CancellationToken.None)).Should().BeTrue();
    }
}
