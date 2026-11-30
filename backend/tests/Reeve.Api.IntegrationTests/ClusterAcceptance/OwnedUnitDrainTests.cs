using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Drain")]
public sealed class OwnedUnitDrainTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_graceful_stop_moves_its_units_within_the_stop_budget_and_three_placement_passes_with_no_overlap()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "owned-drain");
        FencedReplica? drained = null;
        Task? drain = null;
        Exception? failure = null;
        try
        {
            var holder = await factory.StoppableHolderAsync(UnitJournal.Kind);
            var cluster = holder.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;
            var old = await factory.Journal.RunningOnAsync(holder.ReplicaId);
            var moved = holder.Services.GetRequiredService<HeldUnitKinds>().Snapshot();
            var bound = cluster.StopBudget + (3 * cluster.PlacementInterval);

            factory.Journal.StopTime = cluster.StopBudget - cluster.PlacementInterval;
            drained = holder;
            var drainStart = Stopwatch.GetTimestamp();
            drain = holder.DrainAsync(CancellationToken.None);

            var next = await factory.Journal.NextAfterAsync(old, bound + Overrun);
            Stopwatch.GetElapsedTime(drainStart, next.AcquiredAt).Should().BeLessThanOrEqualTo(
                bound, "the release follows the unit's stop within the stop budget, and a placement pass and the new owner's poll follow it");
            next.ReplicaId.Should().NotBe(holder.ReplicaId, "a draining host is never placed on");
            next.Token.Should().BeGreaterThan(old.Token);
            old.StoppingAt.Should().NotBeNull("drain start stops every unit");
            old.LostAt.Should().NotBeNull("the unit's stop returned before the row was released");
            old.LostAt!.Value.Should().BeLessThan(next.AcquiredAt, "the peer's tenure starts only after the old one's unit stopped");

            await Waits.UntilAsync(
                () => moved.All(kind => Holders(factory.Hosts, holder.Services, kind) == 1),
                "every kind the drained host held runs on one other host",
                bound + Overrun);
            Stopwatch.GetElapsedTime(drainStart).Should().BeLessThanOrEqualTo(
                bound, "the last of them was seen within one poll of its takeover");
            holder.Services.GetRequiredService<HeldUnitKinds>().Snapshot().Should().BeEmpty("the drain released every unit the host held");

            await drain.WaitAsync(FencedReplica.Wait);
            drain = null;
            drained = null;
            await factory.RetireAsync(holder);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            factory.Journal.StopTime = TimeSpan.Zero;
            try
            {
                if (drain is not null)
                {
                    await drain.WaitAsync(FencedReplica.Wait);
                }

                if (drained is not null)
                {
                    await factory.RetireAsync(drained);
                }
            }
            catch (Exception stopFailure) when (failure is not null)
            {
                throw new AggregateException("The drained replica did not stop after the test failed.", failure, stopFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }

    private static int Holders(IReadOnlyList<IServiceProvider> hosts, IServiceProvider drained, string kind) =>
        hosts.Count(host => host != drained && host.GetRequiredService<HeldUnitKinds>().Snapshot().Contains(kind));
}
