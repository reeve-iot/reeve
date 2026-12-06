using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClusterMutexTests(ClusterAcceptanceFactory factory)
{
    private static readonly TimeSpan ShortTimeToLive = TimeSpan.FromSeconds(20);

    private static readonly IReadOnlyDictionary<string, string> ShortTiming = new Dictionary<string, string>
    {
        ["ClusterMutex:TimeToLive"] = "00:00:20",
        ["ClusterMutex:RenewInterval"] = "00:00:02",
    };

    private static IClusterMutexProvider ProviderOf(IServiceProvider host) => host.GetRequiredService<IClusterMutexProvider>();

    private static string NewKey() => $"mutex-{Guid.NewGuid():N}";

    [Fact]
    public async Task Two_hosts_contend_for_a_key_and_the_loser_gets_it_after_the_release()
    {
        await RunAsync("mutex-b", null, async b =>
        {
            var key = NewKey();
            var onA = await ProviderOf(factory.Services).TryAcquireAsync(key);
            onA.Should().NotBeNull();

            (await ProviderOf(b.Services).TryAcquireAsync(key)).Should().BeNull("the other host holds the key");
            (await ProviderOf(factory.Services).TryAcquireAsync(key)).Should().BeNull("a held key is not re-entered, on the host that holds it either");
            await onA!.DisposeAsync();

            var onB = await ProviderOf(b.Services).TryAcquireAsync(key);
            onB.Should().NotBeNull("the release was awaited, so the key is free");
            (await onB!.IsValidAsync()).Should().BeTrue();
            await onB.DisposeAsync();
        });
    }

    [Fact]
    public async Task A_crashed_holders_key_frees_within_the_slots_time_to_live()
    {
        await RunAsync("mutex-crash", ShortTiming, async holder =>
        {
            var key = NewKey();
            var zombie = await ProviderOf(holder.Services).TryAcquireAsync(key);
            zombie.Should().NotBeNull();
            (await ProviderOf(factory.Services).TryAcquireAsync(key)).Should().BeNull();

            await factory.StopReplicaAsync(holder);
            var stopped = Stopwatch.StartNew();
            var outlived = await AcceptanceSupport.ScalarAsync<bool>(
                factory, "SELECT max(expires_at) > clock_timestamp() + interval '1 second' FROM reeve_cluster.slot WHERE key = @key", ("key", key));
            outlived.Should().BeTrue("the last renewal was shortly before the stop, so the slot has most of its time to live left");
            (await ProviderOf(factory.Services).TryAcquireAsync(key)).Should().BeNull("the key outlives the process: nothing released it");

            IClusterMutex? taken = null;
            await Waits.UntilAsync(async () => (taken = await ProviderOf(factory.Services).TryAcquireAsync(key)) is not null, "the crashed holder's key frees", ShortTimeToLive + TimeSpan.FromSeconds(10));

            stopped.Elapsed.Should().BeLessThan(ShortTimeToLive + TimeSpan.FromSeconds(3), "the last renewal was before the stop, and the slot ends one time to live after it");
            await taken!.DisposeAsync();
            await DisposeQuietlyAsync(zombie!);
        }, stopsItself: true);
    }

    [Fact]
    public async Task A_draining_holder_keeps_its_key_past_drain_step_4_and_the_end_of_its_member_lease_until_it_releases()
    {
        await RunAsync("mutex-drain", null, async holder =>
        {
            var key = NewKey();
            var mutex = await ProviderOf(holder.Services).TryAcquireAsync(key);
            mutex.Should().NotBeNull();

            var stop = holder.DrainAsync(CancellationToken.None);
            await LostWithinAsync(mutex!, TimeSpan.FromSeconds(30));
            await stop.WaitAsync(TimeSpan.FromSeconds(60));
            (await AcceptanceSupport.MemberStateAsync(factory, holder.ReplicaId)).Should().Be("draining", "step 4 wrote the row");
            await Waits.UntilAsync(
                async () => await AcceptanceSupport.ScalarAsync<bool>(
                    factory, "SELECT lease_expires_at < clock_timestamp() FROM reeve_cluster.member WHERE replica_id = @id", ("id", holder.ReplicaId)),
                "the draining member's lease has ended",
                TimeSpan.FromSeconds(120));

            (await ValidSlotsAsync(key)).Should().Be(1, "the slot is not tied to the member lease: its own renewal keeps it");
            (await ProviderOf(factory.Services).TryAcquireAsync(key)).Should().BeNull("a peer waits for the holder's release");

            await mutex!.DisposeAsync();

            var onPeer = await ProviderOf(factory.Services).TryAcquireAsync(key);
            onPeer.Should().NotBeNull("the holder released it");
            await onPeer!.DisposeAsync();
        });
    }

    [Fact]
    public async Task The_remaining_validity_ends_before_the_slot_can_be_taken()
    {
        await RunAsync("mutex-validity", ShortTiming, async holder =>
        {
            var key = NewKey();
            var mutex = await ProviderOf(holder.Services).TryAcquireAsync(key);
            mutex.Should().NotBeNull();
            var peer = ProviderOf(factory.Services);
            using var cadence = new PeriodicTimer(TimeSpan.FromMilliseconds(700));

            try
            {
                for (var reads = 0; reads < 8; reads++)
                {
                    await cadence.WaitForNextTickAsync();
                    var remaining = mutex!.RemainingValidity;
                    var slotLeft = await SlotLeftAsync(key);

                    remaining.Should().BeGreaterThan(TimeSpan.Zero, "renewals keep restoring the validity");
                    remaining.Should().BeLessThan(slotLeft, "the holder's deadline ends before the slot does");
                    var taken = await peer.TryAcquireAsync(key);
                    if (taken is not null)
                    {
                        await DisposeQuietlyAsync(taken);
                    }

                    taken.Should().BeNull("the slot is held while the holder still reads validity above zero");
                }

                mutex!.Lost.IsCancellationRequested.Should().BeFalse();
            }
            finally
            {
                await DisposeQuietlyAsync(mutex!);
            }

            mutex!.RemainingValidity.Should().Be(TimeSpan.Zero, "a disposed mutex is lost");
        });
    }

    private Task<TimeSpan> SlotLeftAsync(string key) =>
        AcceptanceSupport.ScalarAsync<TimeSpan>(
            factory, "SELECT max(expires_at) - clock_timestamp() FROM reeve_cluster.slot WHERE key = @key", ("key", key));

    private async Task<long> ValidSlotsAsync(string key) =>
        await AcceptanceSupport.ScalarAsync<long>(
            factory, "SELECT count(*) FROM reeve_cluster.slot WHERE key = @key AND expires_at > clock_timestamp()", ("key", key));

    private static async Task LostWithinAsync(IClusterMutex mutex, TimeSpan bound)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = mutex.Lost.UnsafeRegister(_ => lost.TrySetResult(), null);
        await lost.Task.WaitAsync(bound);
    }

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

    private async Task RunAsync(string name, IReadOnlyDictionary<string, string>? settings, Func<FencedReplica, Task> history, bool stopsItself = false)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(TimeSpan.FromSeconds(60));
        FencedReplica? replica = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync(name, settings: settings);
            await history(replica);
            if (stopsItself)
            {
                replica = null;
            }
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
