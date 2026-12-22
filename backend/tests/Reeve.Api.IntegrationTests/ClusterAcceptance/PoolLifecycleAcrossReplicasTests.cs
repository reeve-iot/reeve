using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolLifecycleAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const long InheritedGeneration = long.MaxValue / 2;

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_rotated_token_ends_the_old_process_with_the_revoked_exit_and_every_replica_refuses_its_certificate_until_a_silo_runs_on_the_new_token()
    {
        await RunAsync("pool-rotate", new PoolDeleteProbe(), withType: false, async (rig, pool) =>
        {
            rig.ExitsOf(pool).Should().BeEmpty();

            var rotated = await rig.RotateAsync(pool);

            await Task.WhenAll(rig.Replicas.Select((replica, index) => Waits.UntilAsync(
                () => replica.GetRequiredService<IPoolClientFaultSource>().Current()
                    .Any(fault => fault.PoolId == pool.Id && fault.Kind == PoolClientFaultKind.CertificateRefused),
                $"replica {index} refuses the certificate of the silo that runs on the old token",
                PoolHostBounds.Convergence)));

            var oldProcessExits = await rig.ReplaceSiloAsync(rotated);
            oldProcessExits.Should().NotBeEmpty().And.OnlyContain(code => code == PoolHostExitCodes.TokenRevoked);
            await rig.WaitConnectedOnAllReplicasAsync(rotated);
            foreach (var replica in rig.Replicas)
            {
                var connected = replica.GetRequiredService<IPoolClientRoster>().Connected().Single(candidate => candidate.PoolId == pool.Id);
                await connected.Client.GetGrain<IHostRegistryGrain>(pool.Id).Replicas().WaitAsync(PoolHostBounds.Rest);
            }
        });
    }

    [Fact]
    public async Task A_deleted_pool_leaves_no_rows_or_storage_is_evicted_on_every_replica_and_a_pool_created_again_under_its_id_starts_empty()
    {
        var probe = new PoolDeleteProbe();
        await RunAsync("pool-delete", probe, withType: false, async (rig, pool) =>
        {
            await StoreSupervisorStateAsync(rig, pool);
            (await rig.MembershipRowsAsync(pool)).Should().BePositive();
            (await rig.StorageRowsAsync(pool)).Should().BePositive();
            rig.Replicas.Select(replica => replica.GetRequiredService<PoolClusterStores>().Holds(pool.Id)).Should().AllBeEquivalentTo(true);

            using var response = await rig.DeletePoolAsync(pool);

            response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
            probe.StatusesWhenWithdrawn.Should().NotBeEmpty().And.OnlyContain(status => status == SiloStatus.Dead);
            (await rig.MembershipRowsAsync(pool)).Should().Be(0);
            (await rig.StorageRowsAsync(pool)).Should().Be(0);
            await Task.WhenAll(rig.Replicas.Select((replica, index) => Waits.UntilAsync(
                () => !replica.GetRequiredService<PoolClusterStores>().Holds(pool.Id)
                    && replica.GetRequiredService<IPoolClients>().For(pool.Id) is PoolClientResult.Unknown,
                $"replica {index} drops the client and the cached stores of the deleted pool",
                PoolHostBounds.Convergence)));

            var oldProcessExits = await rig.DisposeSiloAsync(pool);
            oldProcessExits.Should().Contain(PoolHostExitCodes.TokenRevoked);
            var created = await rig.CreatePoolAsync(pool.Id);

            (await rig.MembershipRowsAsync(created)).Should().Be(1);
            var connected = rig.B.Services.GetRequiredService<IPoolClientRoster>().Connected().Single(candidate => candidate.PoolId == created.Id);
            var observed = await connected.Client.GetGrain<IPoolSupervisorGrain>(created.Id).Observe().WaitAsync(PoolHostBounds.Rest);
            observed.Generation.Should().BeLessThan(InheritedGeneration, "the new pool inherits nothing the deleted one stored");
        });
    }

    [Fact]
    public async Task A_pool_that_holds_a_type_is_refused_with_409_and_keeps_its_cluster_and_its_clients()
    {
        var probe = new PoolDeleteProbe();
        await RunAsync("pool-delete-refused", probe, withType: true, async (rig, pool) =>
        {
            await StoreSupervisorStateAsync(rig, pool);

            using var response = await rig.DeletePoolAsync(pool);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await AcceptanceSupport.ErrorCodeAsync(response)).Should().Be(PoolRequestRefusals.PoolHasTypesCode);
            probe.StatusesWhenWithdrawn.Should().BeEmpty();
            (await rig.MembershipRowsAsync(pool)).Should().BePositive();
            (await rig.StorageRowsAsync(pool)).Should().BePositive();
            rig.Replicas.Select(replica => replica.GetRequiredService<IPoolClients>().For(pool.Id)).Should().AllBeOfType<PoolClientResult.Connected>();
        });
    }

    [Fact]
    public async Task A_delete_refused_as_busy_leaves_the_cluster_the_storage_the_token_and_the_clients_untouched()
    {
        var probe = new PoolDeleteProbe();
        await RunAsync("pool-delete-busy", probe, withType: false, async (rig, pool) =>
        {
            await StoreSupervisorStateAsync(rig, pool);
            var holder = await rig.HoldApplicationChangeAsync(pool);

            using (var busy = await rig.DeletePoolAsync(pool))
            {
                busy.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await AcceptanceSupport.ErrorCodeAsync(busy)).Should().Be(Reeve.Infrastructure.Applications.ApplicationRefusedException.Busy);
            }

            probe.StatusesWhenWithdrawn.Should().BeEmpty();
            (await rig.MembershipRowsAsync(pool)).Should().BePositive();
            (await rig.StorageRowsAsync(pool)).Should().BePositive();
            rig.Replicas.Select(replica => replica.GetRequiredService<IPoolClients>().For(pool.Id)).Should().AllBeOfType<PoolClientResult.Connected>();
            using (var scope = rig.B.Services.CreateScope())
            {
                var row = await scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>().PluginPools.AsNoTracking().SingleAsync(candidate => candidate.Id == pool.Id);
                Reeve.Infrastructure.Plugins.Pools.External.PoolTokens.Hash(pool.Token).Should().Be(row.TokenHash);
            }

            await holder.DisposeAsync();
            using var released = await rig.DeletePoolAsync(pool);
            released.StatusCode.Should().Be(HttpStatusCode.NoContent, await released.Content.ReadAsStringAsync());
        });
    }

    [Fact]
    public async Task A_second_delete_on_another_replica_finishes_a_delete_that_stopped_after_the_cluster_rows_were_deleted()
    {
        var probe = new PoolDeleteProbe();
        await RunAsync("pool-delete-resumed", probe, withType: false, async (rig, pool) =>
        {
            await StoreSupervisorStateAsync(rig, pool);
            probe.FailAfterNextErasure();

            using (var stopped = await rig.DeletePoolAsync(pool))
            {
                stopped.StatusCode.Should().Be(HttpStatusCode.Conflict);
            }

            (await rig.MembershipRowsAsync(pool)).Should().Be(0);
            rig.C.Services.GetRequiredService<PoolClusterStores>().Holds(pool.Id).Should().BeTrue("the other replica still holds the table whose version row is gone");

            using var finished = await rig.DeletePoolAsync(pool, rig.C);

            finished.StatusCode.Should().Be(HttpStatusCode.NoContent, await finished.Content.ReadAsStringAsync());
            (await rig.StorageRowsAsync(pool)).Should().Be(0);
        });
    }

    [Fact]
    public async Task A_delete_that_does_not_finish_within_the_action_budget_is_answered_409_and_a_second_delete_finishes_it()
    {
        var probe = new PoolDeleteProbe();
        await RunAsync("pool-delete-budget", probe, withType: false, async (rig, pool) =>
        {
            await StoreSupervisorStateAsync(rig, pool);
            probe.HangNextWithdrawal();
            var first = rig.DeletePoolAsync(pool);
            await probe.Hanging.Task.WaitAsync(PoolHostBounds.Rest);

            probe.Clock.Advance(probe.Limit.Span);
            using var timedOut = await first;

            timedOut.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await AcceptanceSupport.ErrorCodeAsync(timedOut)).Should().Be(PoolRequestRefusals.PoolDeleteTimedOutCode);
            (await rig.MembershipRowsAsync(pool)).Should().BePositive();
            using var second = await rig.DeletePoolAsync(pool);
            second.StatusCode.Should().Be(HttpStatusCode.NoContent, await second.Content.ReadAsStringAsync());
            (await rig.MembershipRowsAsync(pool)).Should().Be(0);
            (await rig.StorageRowsAsync(pool)).Should().Be(0);
        });
    }

    private static async Task StoreSupervisorStateAsync(PoolHostArrangement rig, PoolHostArrangement.HostedPool pool)
    {
        var connected = rig.B.Services.GetRequiredService<IPoolClientRoster>().Connected().Single(candidate => candidate.PoolId == pool.Id);
        await connected.Client.GetGrain<IPoolSupervisorGrain>(pool.Id).Ensure(new DesiredInstances(InheritedGeneration, [])).WaitAsync(PoolHostBounds.Rest);
        await Waits.UntilAsync(async () => await rig.StorageRowsAsync(pool) > 0, "the supervisor of the pool stores its set", PoolHostBounds.Registered);
    }

    private async Task RunAsync(
        string name, PoolDeleteProbe probe, bool withType, Func<PoolHostArrangement, PoolHostArrangement.HostedPool, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name, servicesAtB: probe.Install);
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.WaitConnectedOnAllReplicasAsync(pool);
            if (withType)
            {
                await rig.InstallAsync();
                await rig.AssignAsync(rig.B, pool);
                await rig.WaitAssignedEverywhereAsync(pool);
            }

            await history(rig, pool);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }
}
