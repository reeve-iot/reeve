using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Failover")]
public sealed class OwnedUnitFailoverTests(ClusterAcceptanceFactory factory)
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_unit_whose_owner_is_killed_runs_on_a_peer_within_the_lease_three_placement_passes_and_a_fenced_transaction()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        Exception? failure = null;
        try
        {
            var hosts = factory.Hosts;
            var holder = await UnitKinds.WaitForHolderAsync(hosts, UnitJournal.Kind);
            var cluster = holder.GetRequiredService<IOptions<ClusterOptions>>().Value;
            var old = await factory.Journal.RunningOnAsync(cluster.ReplicaId!);
            var moved = holder.GetRequiredService<HeldUnitKinds>().Snapshot();
            var bound = cluster.LeaseTtl + (3 * cluster.PlacementInterval) + cluster.FencedTransactionTimeout;

            var killedAt = Stopwatch.GetTimestamp();
            factory.Kill(holder);

            var next = await factory.Journal.NextAfterAsync(old, bound + Overrun);
            Stopwatch.GetElapsedTime(killedAt, next.AcquiredAt).Should().BeLessThanOrEqualTo(
                bound, "the dead owner's lease runs out, the placer assigns its row and the peer's poll starts it");
            Stopwatch.GetElapsedTime(killedAt, next.AcquiredAt).Should().BeGreaterThanOrEqualTo(
                cluster.SafetyMargin + cluster.StopBudget, "a serving owner's lease outlives the kill by the margin its fence start keeps");
            next.ReplicaId.Should().NotBe(old.ReplicaId, "a host that cannot reach the database cannot serve, so it is never placed on");
            next.Token.Should().BeGreaterThan(old.Token, "a takeover is a new tenure");
            old.StoppingAt.Should().NotBeNull("the killed host's renewal failed long before its lease ran out");
            old.StoppingAt!.Value.Should().BeLessThan(next.AcquiredAt, "the old tenure was told to stop before the peer's started");

            await Waits.UntilAsync(
                () => moved.All(kind => Holders(factory.Hosts, holder, kind) == 1),
                "every kind the killed host held runs on one peer",
                bound + Overrun);
            Stopwatch.GetElapsedTime(killedAt).Should().BeLessThanOrEqualTo(
                bound, "the last of them was seen within one poll of its takeover");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private static int Holders(IReadOnlyList<IServiceProvider> hosts, IServiceProvider killed, string kind) =>
        hosts.Count(host => host != killed && host.GetRequiredService<HeldUnitKinds>().Snapshot().Contains(kind));
}
