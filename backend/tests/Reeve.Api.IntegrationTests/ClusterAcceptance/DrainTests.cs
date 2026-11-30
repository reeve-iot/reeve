using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class DrainTests(ClusterAcceptanceFactory factory)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_drain_lets_a_running_write_finish_and_be_acknowledged_and_refuses_new_requests()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        var probe = new ClusterWriteProbe();
        FencedReplica? draining = null;
        Exception? failure = null;
        try
        {
            draining = await factory.StartReplicaAsync("drain", services =>
            {
                services.AddSingleton(probe);
                services.AddControllers().AddApplicationPart(typeof(ClusterWriteProbeController).Assembly);
            });
            var running = draining.Client.PostAsync("/test-cluster/write/held?commitsBeforeGate=1", content: null);
            await probe.Entered("held").WaitAsync(FencedReplica.Wait);

            var stop = draining.DrainAsync(CancellationToken.None);
            await ReplicaPhases.WaitForPhaseAsync(draining.Services, ReplicaPhase.Draining, Bound);

            using var refused = await draining.Client.GetAsync("/api/rooms");
            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await AcceptanceSupport.ErrorCodeAsync(refused)).Should().Be("replica_not_serving");
            await Task.WhenAny(stop, Task.Delay(TimeSpan.FromMilliseconds(500)));
            stop.IsCompleted.Should().BeFalse("step 4 waits for the request that was running when the drain began");

            probe.Release();
            using var finished = await running.WaitAsync(FencedReplica.Wait);
            finished.StatusCode.Should().Be(HttpStatusCode.OK, "the request's acknowledgement ran normally while the replica drained");
            await stop.WaitAsync(Bound);
            (await AcceptanceSupport.MemberStateAsync(factory, draining.ReplicaId)).Should().Be("draining");
            await factory.StopReplicaAsync(draining);
            draining = null;
            factory.AssertStillServing();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            probe.Release();
            try
            {
                if (draining is not null)
                {
                    await factory.StopReplicaAsync(draining);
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

    [Fact]
    public async Task A_drain_answers_an_acknowledgement_wait_still_pending_at_its_end_unconfirmed_draining()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        FencedReplica? draining = null;
        FencedReplica? stalled = null;
        Exception? failure = null;
        try
        {
            draining = await factory.StartReplicaAsync("drain");
            stalled = await factory.StartReplicaAsync("stall");
            ClusterAcceptanceFactory.FaultsOf(stalled.Services).Fail(MediaPlaneReconciler.Type);

            var faults = ClusterAcceptanceFactory.FaultsOf(stalled.Services);
            var attemptsBefore = faults.Attempts(MediaPlaneReconciler.Type);
            await using var scope = draining.Services.CreateAsyncScope();
            var seq = await AppendAsync(scope.ServiceProvider);
            var pending = scope.ServiceProvider.GetRequiredService<IChangeAck>().WaitAppliedAsync(seq);
            await Waits.UntilAsync(
                () => faults.Attempts(MediaPlaneReconciler.Type) > attemptsBefore, "the stalled peer has tried the entry and failed");
            pending.IsCompleted.Should().BeFalse("the stalled peer is in the wait set and has not applied the entry");

            await draining.DrainAsync(CancellationToken.None);

            var outcome = await pending.WaitAsync(Bound);
            outcome.Should().Be(new AckOutcome.Unconfirmed(UnconfirmedReason.Draining), "drain step 4 answers the waits still pending");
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
                if (stalled is not null)
                {
                    ClusterAcceptanceFactory.FaultsOf(stalled.Services).ClearAll();
                    await factory.StopReplicaAsync(stalled);
                }

                if (draining is not null)
                {
                    await factory.StopReplicaAsync(draining);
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

    private static async Task<long> AppendAsync(IServiceProvider scope)
    {
        var connectionString = scope.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var seq = await scope.GetRequiredService<IChangeLog>().AppendAsync(transaction, [new ChangeEntry(MediaPlaneReconciler.Type)]);
        await transaction.CommitAsync();
        return seq;
    }
}
