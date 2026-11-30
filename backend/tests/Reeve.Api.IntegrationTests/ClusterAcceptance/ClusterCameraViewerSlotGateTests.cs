using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClusterCameraViewerSlotGateTests(ClusterAcceptanceFactory factory)
{
    private static ICameraViewerSlotGate GateOf(IServiceProvider host) => host.GetRequiredService<ICameraViewerSlotGate>();

    private async Task<long> ExpireAsync(string slotId) =>
        await AcceptanceSupport.ScalarAsync<long>(
            factory,
            "WITH ended AS (UPDATE reeve_cluster.slot SET expires_at = clock_timestamp() - interval '1 second' WHERE id = @id RETURNING 1) SELECT count(*) FROM ended",
            ("id", slotId));

    [Fact]
    public async Task The_viewer_and_event_media_budgets_never_share()
    {
        await RunAsync("camera-budgets", async b =>
        {
            var camera = Guid.NewGuid();
            var gate = GateOf(b.Services);

            (await gate.TryAcquireAsync(camera, "viewer-1", 1, default)).Should().BeTrue();
            (await gate.TryAcquireAsync(camera, "viewer-2", 1, default)).Should().BeFalse("the viewer budget is full");
            (await gate.TryAcquireAsync(camera, "clip-1", 1, default, CameraSlotBudget.EventMedia))
                .Should().BeTrue("a notification link must not be turned away by a full viewer budget");
            (await gate.TryAcquireAsync(camera, "clip-2", 1, default, CameraSlotBudget.EventMedia)).Should().BeFalse();

            await gate.ReleaseAsync(camera, "clip-1", CameraSlotBudget.EventMedia);
            (await gate.TryAcquireAsync(camera, "viewer-3", 1, default)).Should().BeFalse("a clip's release frees no viewer slot");
            (await gate.TryAcquireAsync(camera, "clip-3", 1, default, CameraSlotBudget.EventMedia)).Should().BeTrue();
        });
    }

    [Fact]
    public async Task The_limit_holds_across_two_providers_and_a_release_on_one_frees_the_slot_on_the_other()
    {
        await RunAsync("camera-limit", async b =>
        {
            var camera = Guid.NewGuid();
            var onA = GateOf(factory.Services);
            var onB = GateOf(b.Services);

            (await onA.TryAcquireAsync(camera, "a-1", 2, default)).Should().BeTrue();
            (await onB.TryAcquireAsync(camera, "b-1", 2, default)).Should().BeTrue();
            (await onA.TryAcquireAsync(camera, "a-2", 2, default)).Should().BeFalse("two viewers are counted across both hosts");
            (await onB.TryAcquireAsync(camera, "b-2", 2, default)).Should().BeFalse();

            await onB.ReleaseAsync(camera, "b-1");

            (await onA.TryAcquireAsync(camera, "a-2", 2, default)).Should().BeTrue();
            (await onB.TryAcquireAsync(camera, "b-2", 2, default)).Should().BeFalse();
        });
    }

    [Fact]
    public async Task A_renewal_keeps_the_slot_and_a_lapsed_one_is_reclaimed_within_the_budget_or_refused_without_room()
    {
        await RunAsync("camera-lapse", async b =>
        {
            var camera = Guid.NewGuid();
            var onA = GateOf(factory.Services);
            var onB = GateOf(b.Services);

            (await onA.TryAcquireAsync(camera, "watcher", 1, default)).Should().BeTrue();
            (await onA.RenewAsync(camera, "watcher", 1)).Should().Be(CameraSlotRenewalResult.Renewed);

            (await ExpireAsync("watcher")).Should().Be(1);
            (await onA.RenewAsync(camera, "watcher", 1)).Should().Be(CameraSlotRenewalResult.Reclaimed, "nobody took the room");
            (await onA.RenewAsync(camera, "watcher", 1)).Should().Be(CameraSlotRenewalResult.Renewed, "the reclaimed slot is held again");

            (await ExpireAsync("watcher")).Should().Be(1);
            (await onB.TryAcquireAsync(camera, "peer", 1, default)).Should().BeTrue("the lapsed slot no longer counts");
            (await onA.RenewAsync(camera, "watcher", 1)).Should().Be(CameraSlotRenewalResult.Refused);
            (await onA.TryAcquireAsync(camera, "third", 1, default)).Should().BeFalse("only the peer holds the camera");
        });
    }

    [Fact]
    public async Task A_draining_replica_refuses_new_viewers_and_keeps_renewing_the_ones_it_has()
    {
        await RunAsync("camera-drain", async holder =>
        {
            var camera = Guid.NewGuid();
            var gate = GateOf(holder.Services);
            (await gate.TryAcquireAsync(camera, "socket", 2, default)).Should().BeTrue();

            await holder.DrainAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

            (await gate.TryAcquireAsync(camera, "late", 2, default)).Should().BeFalse("a replica that is not serving admits nobody");
            (await gate.RenewAsync(camera, "socket", 2)).Should().Be(CameraSlotRenewalResult.Renewed, "a draining holder's slot stays valid until it is released");
            await gate.ReleaseAsync(camera, "socket");
            (await GateOf(factory.Services).TryAcquireAsync(camera, "peer", 1, default)).Should().BeTrue();
        });
    }

    [Fact]
    public async Task A_database_error_admits_the_viewer_and_makes_a_renewal_unavailable()
    {
        await RunAsync("camera-outage", async holder =>
        {
            var camera = Guid.NewGuid();
            var gate = GateOf(holder.Services);
            (await gate.TryAcquireAsync(camera, "held", 1, default)).Should().BeTrue();

            factory.Kill(holder.Services);
            try
            {
                (await gate.TryAcquireAsync(camera, "outage", 1, default)).Should().BeTrue("the gate degrades open on a database error");
                (await gate.RenewAsync(camera, "held", 1)).Should().Be(CameraSlotRenewalResult.Unavailable);
            }
            finally
            {
                factory.Reconnect(holder.Services);
            }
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
