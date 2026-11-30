using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "FencedConnection")]
public sealed class FencedConnectionHolderTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ReadmissionBound = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_fenced_holders_connection_closes_at_step_0_a_peer_connects_after_step_3_and_the_readmitted_host_needs_a_new_lease()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "fenced-connection");
        var cluster = factory.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;

        var slack = cluster.RenewTimeout;

        var closeTime = 2 * cluster.RenewTimeout;
        var journal = new ConnectionJournal();
        var resource = $"bridge-{Guid.NewGuid():N}";
        var holders = ConnectionHolder.StartOn(factory.Hosts, resource, closeTime, journal);
        Exception? failure = null;
        try
        {
            var old = await journal.FirstAsync(_ => true, "one host connects");
            var holder = FenceSteps.HostOf(factory, old.ReplicaId);
            var step0 = FenceSteps.LeavesServingAsync(holder);

            await factory.StallFenceAsync(holder);
            var fencedAt = await step0;
            await Waits.UntilAsync(() => old.LostAt is not null, "the fenced holder's lease fired Lost");
            Stopwatch.GetElapsedTime(fencedAt, old.LostAt!.Value).Duration().Should().BeLessThanOrEqualTo(
                slack, "Lost fires at fence step 0, on the same phase change");
            var oldLock = factory.Mutexes.Of(holders[0].Key).First(tenure => tenure.ReplicaId == old.ReplicaId);
            oldLock.LostAt.Should().BeLessThan(
                oldLock.RenewalRefusedAt ?? long.MaxValue, "Lost comes from the phase change, not from a renewal refused after it");

            var next = await journal.FirstAsync(tenure => tenure.OpenedAt > old.OpenedAt, "a peer connects", cluster.RenewTimeout + Overrun);
            next.ReplicaId.Should().NotBe(old.ReplicaId, "a fenced host is refused every acquire");
            Stopwatch.GetElapsedTime(fencedAt, next.OpenedAt).Should().BeGreaterThan(
                -slack, "the peers contend from the start, so a grant before step 0, by more than a stamp's latency, is a second holder");
            Stopwatch.GetElapsedTime(fencedAt, next.OpenedAt).Should().BeLessThanOrEqualTo(
                cluster.RenewTimeout + ConnectionHolder.RetryInterval + slack,
                "the slot ends at step 3, at most RenewTimeout after step 0, and the peer's next retry takes it");
            await Waits.UntilAsync(() => old.ClosedAt is not null, "the fenced holder's connection closed", closeTime + Overrun);
            Stopwatch.GetElapsedTime(next.OpenedAt, old.ClosedAt!.Value).Should().BeLessThanOrEqualTo(
                closeTime + slack, "a connection that observes Lost overlaps its successor by at most its close time");

            ClusterAcceptanceFactory.FaultsOf(holder).ClearAll();
            await ReplicaPhases.WaitForPhaseAsync(holder, ReplicaPhase.Serving, ReadmissionBound);
            await Task.Delay(3 * ConnectionHolder.RetryInterval);
            old.Lease.Lost.IsCancellationRequested.Should().BeTrue("Lost is final");
            (await old.Lease.IsStillOwnedAsync()).Should().BeFalse("an old lease reads invalid after readmission");
            journal.Tenures.Where(tenure => tenure.ReplicaId == old.ReplicaId).Should().ContainSingle(
                "the readmitted host's loop is refused while the peer holds the resource, so the old connection does not resume");

            foreach (var other in holders.Where(h => h.ReplicaId != old.ReplicaId))
            {
                await other.DisposeAsync();
            }

            var again = await journal.FirstAsync(tenure => tenure.ReplicaId == old.ReplicaId && tenure != old, "the readmitted host connects again", Overrun);
            again.OpenedAt.Should().BeGreaterThan(next.ClosedAt!.Value, "it acquired only after the peer closed and began its release");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            foreach (var holder in holders)
            {
                await holder.DisposeAsync();
            }

            await factory.RestoreFleetAsync(failure);
        }
    }
}
