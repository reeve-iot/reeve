using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class DrainSlotTenureTests(ClusterAcceptanceFactory factory)
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    [Fact]
    [Trait("History", "DrainHolderPastLease")]
    public async Task A_holder_whose_stop_runs_past_the_member_lease_keeps_its_slot_until_it_releases_it()
    {
        await StartFleetAsync();
        var holder = new SlowStoppingHolder();
        FencedReplica? replica = null;
        Task? stop = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync("slot-drain", services => services.AddSingleton<IHostedService>(holder));
            var cluster = replica.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;

            var slack = cluster.RenewTimeout;
            var key = NewKey();
            var mutex = await ProviderOf(replica.Services).TryAcquireAsync(key);
            mutex.Should().NotBeNull();
            holder.Hold(mutex!);
            var lost = LostAtAsync(mutex!);

            var stopStart = Stopwatch.GetTimestamp();
            stop = factory.StopReplicaAsync(replica);
            var lostAt = await lost.WaitAsync(Overrun);
            lostAt.Should().BeGreaterThan(stopStart, "Lost is the drain's, not an earlier loss");
            Stopwatch.GetElapsedTime(stopStart, lostAt).Should().BeLessThanOrEqualTo(
                slack, "Lost fires at drain start, not when the host stops this holder");
            await holder.Stopping.WaitAsync(FencedReplica.Wait);
            (await AcceptanceSupport.MemberStateAsync(factory, replica.ReplicaId)).Should().Be("draining", "drain step 4 ran before the host stopped its services");

            var onA = AcquireOnAAsync(key, cluster.LeaseTtl + Overrun + Overrun);

            await Waits.UntilAsync(() => LeaseEndedAsync(replica.ReplicaId), "the draining member's lease has ended", cluster.LeaseTtl + Overrun);
            (await ValidSlotsAsync(key)).Should().Be(1, "the slot is renewed on its own, not with the member lease");
            onA.IsCompleted.Should().BeFalse("a peer contending since before the lease ended waits for the holder's release");
            var releaseStartedAt = Stopwatch.GetTimestamp();
            holder.Release();
            await holder.Released.WaitAsync(Overrun);
            (await onA).Should().BeGreaterThan(releaseStartedAt, "the peer's slot begins after the holder let go of its own, so they never overlap");

            await stop.WaitAsync(FencedReplica.Wait);
            stop = null;
            replica = null;
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            holder.Release();
            await CleanUpAsync(replica, stop, failure);
        }
    }

    [Fact]
    [Trait("History", "DrainHolderKilled")]
    public async Task Killing_a_draining_holder_frees_its_slot_within_the_slots_time_to_live()
    {
        await StartFleetAsync();
        FencedReplica? replica = null;
        IClusterMutex? zombie = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync("slot-kill");
            var timeToLive = replica.Services.GetRequiredService<IOptions<ClusterMutexOptions>>().Value.TimeToLive;

            var slack = replica.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.RenewTimeout;
            var key = NewKey();
            var requestedAt = Stopwatch.GetTimestamp();
            zombie = await ProviderOf(replica.Services).TryAcquireAsync(key);
            zombie.Should().NotBeNull();
            var lost = LostAtAsync(zombie!);

            var drain = replica.DrainAsync(CancellationToken.None);
            await lost.WaitAsync(Overrun);
            var killedAt = Stopwatch.GetTimestamp();
            factory.Kill(replica.Services);

            (await ProviderOf(factory.Services).TryAcquireAsync(key)).Should().BeNull("the slot outlives the process: nothing released it");
            var acquiredAt = await AcquireOnAAsync(key, timeToLive + Overrun);
            Stopwatch.GetElapsedTime(killedAt, acquiredAt).Should().BeLessThanOrEqualTo(
                timeToLive + slack, "the last renewal came before the kill, and the slot ends one time to live after it");
            Stopwatch.GetElapsedTime(requestedAt, acquiredAt).Should().BeGreaterThanOrEqualTo(
                timeToLive, "nothing releases a dead holder's slot: it ends no sooner than one time to live after its grant");

            await DisposeQuietlyAsync(zombie!);
            zombie = null;
            factory.Reconnect(replica.Services);
            await QuietlyAsync(drain.WaitAsync(FencedReplica.Wait));
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (zombie is not null)
            {
                await DisposeQuietlyAsync(zombie);
            }

            if (replica is not null)
            {
                factory.Reconnect(replica.Services);
            }

            await CleanUpAsync(replica, null, failure);
        }
    }

    private async Task StartFleetAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
    }

    private async Task CleanUpAsync(FencedReplica? replica, Task? stop, Exception? failure)
    {
        try
        {
            if (stop is not null)
            {
                await stop.WaitAsync(FencedReplica.Wait);
            }
            else if (replica is not null)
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

    private static IClusterMutexProvider ProviderOf(IServiceProvider host) => host.GetRequiredService<IClusterMutexProvider>();

    private static string NewKey() => $"acceptance-slot-{Guid.NewGuid():N}";

    private async Task<long> AcquireOnAAsync(string key, TimeSpan bound)
    {
        IClusterMutex? taken = null;
        await Waits.UntilAsync(
            async () => (taken = await ProviderOf(factory.Services).TryAcquireAsync(key)) is not null, "a peer acquires the key", bound);
        var at = Stopwatch.GetTimestamp();
        await taken!.DisposeAsync();
        return at;
    }

    private static Task<long> LostAtAsync(IClusterMutex mutex)
    {
        var lost = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        mutex.Lost.UnsafeRegister(_ => lost.TrySetResult(Stopwatch.GetTimestamp()), null);
        return lost.Task;
    }

    private Task<bool> LeaseEndedAsync(string replicaId) =>
        AcceptanceSupport.ScalarAsync<bool>(
            factory, "SELECT lease_expires_at < clock_timestamp() FROM reeve_cluster.member WHERE replica_id = @id", ("id", replicaId));

    private async Task<long> ValidSlotsAsync(string key) =>
        await AcceptanceSupport.ScalarAsync<long>(
            factory, "SELECT count(*) FROM reeve_cluster.slot WHERE key = @key AND expires_at > clock_timestamp()", ("key", key));

    private static async Task DisposeQuietlyAsync(IClusterMutex mutex)
    {
        try
        {
            await mutex.DisposeAsync();
        }
        catch (Exception)
        {
        }
    }

    private static async Task QuietlyAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
        }
    }

    private sealed class SlowStoppingHolder : IHostedService
    {
        private readonly TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<long> released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IClusterMutex? mutex;

        public Task Stopping => stopping.Task;

        public Task<long> Released => released.Task;

        public void Hold(IClusterMutex held) => mutex = held;

        public void Release() => release.TrySetResult();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            stopping.TrySetResult();
            await release.Task;
            if (mutex is not null)
            {
                await mutex.DisposeAsync();
            }

            released.TrySetResult(Stopwatch.GetTimestamp());
        }
    }
}
