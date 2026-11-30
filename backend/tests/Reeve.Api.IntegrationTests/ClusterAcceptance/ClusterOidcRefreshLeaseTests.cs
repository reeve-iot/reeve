using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Authentication;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClusterOidcRefreshLeaseTests(ClusterAcceptanceFactory factory)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private static IOidcRefreshLease LeaseOf(IServiceProvider host) => host.GetRequiredService<IOidcRefreshLease>();

    private static string NewSession() => "session-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task While_one_host_holds_a_sessions_lease_the_other_is_refused_for_it_and_granted_another_session()
    {
        await RunAsync("oidc-lease-held", async b =>
        {
            var (session, other) = (NewSession(), NewSession());
            var onA = LeaseOf(factory.Services);
            var onB = LeaseOf(b.Services);

            (await onA.TryTakeAsync(session, "holder-a", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);
            (await onB.TryTakeAsync(session, "holder-b", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Held, "a peer holds this session's refresh");
            (await onB.TryTakeAsync(other, "holder-b", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken, "another session's refresh is not blocked");


            await onA.ReleaseAsync(session, "holder-a");
            await onB.ReleaseAsync(other, "holder-b");
        });
    }

    [Fact]
    public async Task After_the_holder_releases_the_other_host_takes_the_lease()
    {
        await RunAsync("oidc-lease-release", async b =>
        {
            var session = NewSession();
            var onA = LeaseOf(factory.Services);
            var onB = LeaseOf(b.Services);
            (await onA.TryTakeAsync(session, "holder-a", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);

            await onA.ReleaseAsync(session, "holder-a");

            (await onB.TryTakeAsync(session, "holder-b", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken, "the release was awaited");
            await onB.ReleaseAsync(session, "holder-b");
        });
    }

    [Fact]
    public async Task A_fenced_holders_lease_frees_for_a_peer_well_inside_its_time_to_live()
    {
        await RunAsync("oidc-lease-fence", async holder =>
        {
            var session = NewSession();
            (await LeaseOf(holder.Services).TryTakeAsync(session, "holder-fenced", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);

            await holder.FenceAsync();

            (await LeaseOf(holder.Services).TryTakeAsync(NewSession(), "holder-fenced", Ttl))
                .Should().Be(OidcRefreshLeaseOutcome.Refused, "a fenced host decides nothing");
            await Waits.UntilAsync(
                async () => await LeaseOf(factory.Services).TryTakeAsync(session, "holder-peer", Ttl) == OidcRefreshLeaseOutcome.Taken,
                "a peer takes the lease once the fenced member's slot no longer counts, well inside the 30 s time to live a lapse would take",
                TimeSpan.FromSeconds(15));
            await LeaseOf(factory.Services).ReleaseAsync(session, "holder-peer");
        });
    }

    private async Task RunAsync(string name, Func<FencedReplica, Task> history)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(TimeSpan.FromSeconds(60));
        FencedReplica? replica = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync(name);
            await history(replica);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                if (replica is not null)
                {
                    await factory.StopReplicaAsync(replica);
                }
            }
            catch (Exception stopFailure) when (failure is not null)
            {
                throw new AggregateException("A replica did not stop after the test failed.", failure, stopFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }
}
