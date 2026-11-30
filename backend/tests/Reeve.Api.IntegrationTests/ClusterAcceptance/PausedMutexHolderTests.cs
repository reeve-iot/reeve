using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Pause")]
public sealed class PausedMutexHolderTests(ClusterAcceptanceFactory factory)
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private static readonly IReadOnlyDictionary<string, string> ShortTiming = new Dictionary<string, string>
    {
        ["ClusterMutex:TimeToLive"] = "00:00:12",
        ["ClusterMutex:RenewInterval"] = "00:00:02",
    };

    [Fact]
    public async Task A_holder_frozen_past_its_validity_reads_invalid_at_resume_and_lands_at_most_the_effect_it_had_checked()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await CreateEffectTableAsync();
        var clock = new PausableTimeProvider();
        FencedReplica? replica = null;
        IClusterMutex? mutex = null;
        IClusterMutex? onPeer = null;
        EffectHolder? effects = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync(
                "pause", services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)), ShortTiming);
            var timeToLive = replica.Services.GetRequiredService<IOptions<ClusterMutexOptions>>().Value.TimeToLive;

            var slack = replica.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.RenewTimeout;
            var key = $"acceptance-pause-{Guid.NewGuid():N}";
            mutex = await ProviderOf(replica.Services).TryAcquireAsync(key);
            mutex.Should().NotBeNull();
            effects = new EffectHolder(mutex!, factory.PostgresConnectionString);
            await Waits.UntilAsync(async () => await EffectsAsync(mutex!.Token) >= 2, "the holder acts while its mutex is valid");

            var parked = effects.ParkNext();
            await parked.WaitAsync(Overrun);
            clock.Pause();
            var frozenAt = Stopwatch.GetTimestamp();
            var slotLeft = await SlotLeftAsync(key);
            var landedBeforeFreeze = await EffectsAsync(mutex!.Token);

            await Waits.UntilAsync(
                async () => (onPeer = await ProviderOf(factory.Services).TryAcquireAsync(key)) is not null, "A acquires the key", timeToLive + Overrun);
            var frozenFor = Stopwatch.GetElapsedTime(frozenAt);
            frozenFor.Should().BeGreaterThanOrEqualTo(slotLeft, "A is refused while the frozen holder's slot is still valid in the database");
            frozenFor.Should().BeLessThanOrEqualTo(
                timeToLive + slack, "the frozen host renews nothing, so its slot ends one time to live after the last renewal");

            mutex.Lost.IsCancellationRequested.Should().BeFalse("the deadline timer is held, so Lost does not answer the check below");
            effects.Release();
            await effects.Ended.WaitAsync(Overrun);
            (await EffectsAsync(mutex.Token)).Should().Be(
                landedBeforeFreeze + 1, "the effect whose check preceded the freeze lands, and the next check reads invalid");
            (await mutex.IsValidAsync()).Should().BeFalse("the deadline passed on the monotonic clock, which the freeze does not stop");
            mutex.Lost.IsCancellationRequested.Should().BeTrue("the read that found the deadline passed made the loss final");

            clock.Resume();
            (await mutex.IsValidAsync()).Should().BeFalse("the renewals the freeze held cannot make the mutex valid again");
            (await onPeer!.IsValidAsync()).Should().BeTrue("the peer's tenure began once the frozen one had ended");
            (await ProviderOf(replica.Services).TryAcquireAsync(key)).Should().BeNull("the resumed host acquires only once the peer releases");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            clock.Resume();
            effects?.Release();
            if (onPeer is not null)
            {
                await onPeer.DisposeAsync();
            }

            if (mutex is not null)
            {
                await mutex.DisposeAsync();
            }

            if (replica is not null)
            {
                await factory.StopReplicaAsync(replica);
            }

            await factory.RestoreFleetAsync(failure);
        }
    }

    private static IClusterMutexProvider ProviderOf(IServiceProvider host) => host.GetRequiredService<IClusterMutexProvider>();

    private async Task CreateEffectTableAsync()
    {
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "CREATE SCHEMA IF NOT EXISTS acceptance; CREATE TABLE IF NOT EXISTS acceptance.paused_effect (token text NOT NULL, seq int NOT NULL);",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task<TimeSpan> SlotLeftAsync(string key) =>
        AcceptanceSupport.ScalarAsync<TimeSpan>(
            factory, "SELECT max(expires_at) - clock_timestamp() FROM reeve_cluster.slot WHERE key = @key", ("key", key));

    private async Task<long> EffectsAsync(string token) =>
        await AcceptanceSupport.ScalarAsync<long>(factory, "SELECT count(*) FROM acceptance.paused_effect WHERE token = @token", ("token", token));

    private sealed class EffectHolder
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? park;

        public EffectHolder(IClusterMutex mutex, string connectionString) => Ended = RunAsync(mutex, connectionString);

        public Task Ended { get; }

        public Task ParkNext()
        {
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref park, parked);
            return parked.Task;
        }

        public void Release() => release.TrySetResult();

        private async Task RunAsync(IClusterMutex mutex, string connectionString)
        {
            await Task.Yield();
            var seq = 0;
            while (await mutex.IsValidAsync())
            {
                if (Interlocked.Exchange(ref park, null) is { } parked)
                {
                    parked.TrySetResult();
                    await release.Task;
                }

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("INSERT INTO acceptance.paused_effect (token, seq) VALUES (@token, @seq)", connection);
                command.Parameters.AddWithValue("token", mutex.Token);
                command.Parameters.AddWithValue("seq", ++seq);
                await command.ExecuteNonQueryAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }
        }
    }
}
