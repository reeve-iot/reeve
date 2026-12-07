using Reeve.Application.Bootstrap;
using System.Diagnostics;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class WorkloadLeadershipTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        factory.Clock.Reset();
        host.Dispose();
    }

    private static IWorkloadLeaderElection ElectionOf(IServiceProvider services) =>
        new WorkloadLeaderElection(services.GetRequiredService<IClusterMutexProvider>(), services.GetRequiredService<ISafeModeState>());

    [Fact]
    public async Task One_engine_leads_across_hosts_and_the_next_leads_after_the_resignation()
    {
        await RunAsync("wl-one", async other =>
        {
            var onA = await ElectionOf(factory.Services).TryAcquireAsync(CancellationToken.None);
            onA.Should().NotBeNull();

            (await ElectionOf(other.Services).TryAcquireAsync(CancellationToken.None)).Should().BeNull("host A leads");
            (await ElectionOf(factory.Services).TryAcquireAsync(CancellationToken.None)).Should().BeNull("a leader is not elected twice");
            await onA!.DisposeAsync();

            var onOther = await ElectionOf(other.Services).TryAcquireAsync(CancellationToken.None);
            onOther.Should().NotBeNull("the resignation was awaited");
            onOther!.Lost.IsCancellationRequested.Should().BeFalse();
            await onOther.DisposeAsync();
        });
    }

    [Fact]
    public async Task Leadership_moves_on_a_fence_and_a_readmitted_host_elects_again()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await AcceptanceSupport.AdministratorAsync(factory, "wl-fence");
        FencedReplica? stalled = null;
        IWorkloadLeadership? old = null;
        IWorkloadLeadership? onA = null;
        Exception? failure = null;
        try
        {
            stalled = await factory.StartReplicaAsync("wl-fence");
            old = await ElectionOf(stalled.Services).TryAcquireAsync(CancellationToken.None);
            old.Should().NotBeNull();

            var faults = ClusterAcceptanceFactory.FaultsOf(stalled.Services);
            faults.Fail(MediaPlaneReconciler.Type);
            var (write, elapsed) = await AcceptanceSupport.TimedAsync(() => host.PutAsJsonAsync(
                "api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(false, true, false)));
            using (write)
            {
                await AcceptanceSupport.AssertAcknowledgedAsync(factory, write, elapsed);
            }

            await LostWithinAsync(Bound, old!.Lost);
            await ReplicaPhases.WaitForPhaseAsync(stalled.Services, ReplicaPhase.Fenced, Bound);

            await Waits.UntilAsync(
                async () => (onA = await ElectionOf(factory.Services).TryAcquireAsync(CancellationToken.None)) is not null,
                "a peer leads once the fenced host's slot ended",
                Bound);

            faults.Clear(MediaPlaneReconciler.Type);
            await ReplicaPhases.WaitForPhaseAsync(stalled.Services, ReplicaPhase.Serving, Bound + TimeSpan.FromSeconds(30));
            old.Lost.IsCancellationRequested.Should().BeTrue("readmission never revives the old leadership");
            await old.DisposeAsync();

            (await ElectionOf(stalled.Services).TryAcquireAsync(CancellationToken.None)).Should().BeNull("the peer leads now");
            await onA!.DisposeAsync();
            var again = await ElectionOf(stalled.Services).TryAcquireAsync(CancellationToken.None);
            again.Should().NotBeNull("the readmitted host elects again");
            again!.Lost.IsCancellationRequested.Should().BeFalse();
            await again.DisposeAsync();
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
    public async Task A_draining_leader_stops_its_units_at_drain_start_and_a_peer_leads_only_after_the_resignation()
    {
        await RunAsync("wl-drain", async holder =>
        {
            var leadership = await ElectionOf(holder.Services).TryAcquireAsync(CancellationToken.None);
            leadership.Should().NotBeNull();

            var letUnitsStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resignStarted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var engine = Task.Run(async () =>
            {
                await LostWithinAsync(TimeSpan.FromSeconds(120), leadership!.Lost);
                await letUnitsStop.Task;
                resignStarted.TrySetResult(Stopwatch.GetTimestamp());
                await leadership.DisposeAsync();
            });

            var stop = holder.DrainAsync(CancellationToken.None);
            await LostWithinAsync(TimeSpan.FromSeconds(30), leadership!.Lost);

            for (var poll = 0; poll < 5; poll++)
            {
                (await ElectionOf(factory.Services).TryAcquireAsync(CancellationToken.None)).Should().BeNull("a peer waits while the units stop");
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }

            resignStarted.Task.IsCompleted.Should().BeFalse();
            letUnitsStop.SetResult();

            IWorkloadLeadership? onPeer = null;
            await Waits.UntilAsync(
                async () => (onPeer = await ElectionOf(factory.Services).TryAcquireAsync(CancellationToken.None)) is not null,
                "the peer leads once the draining leader resigned",
                Bound);
            var peerLed = Stopwatch.GetTimestamp();

            (await resignStarted.Task.WaitAsync(Bound)).Should().BeLessThanOrEqualTo(peerLed, "the peer leads only after the resignation began");
            await engine.WaitAsync(Bound);
            await stop.WaitAsync(Bound);
            await onPeer!.DisposeAsync();
        });
    }

    private static async Task LostWithinAsync(TimeSpan bound, CancellationToken lost)
    {
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lost.UnsafeRegister(_ => fired.TrySetResult(), null);
        await fired.Task.WaitAsync(bound, TestContext.Current.CancellationToken);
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
