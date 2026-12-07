using System.Diagnostics;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationRaceTests(RedisContainerFixture redis, ITestOutputHelper output) : ObservationStoreTestBase(redis)
{
    private const int MinRounds = 30;
    private const int MaxRounds = 400;
    private const int RequiredObservations = 3;

    private const int WritesPerOrphanRound = 8;

    private const int OpenRaceMinRounds = 200;
    private static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(60);

    private static readonly Guid P = Guid.NewGuid();
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();

    [Fact]
    public async Task An_open_reported_as_opened_has_recorded_its_marker_even_while_another_replica_writes_the_cursor()
    {
        var others = new List<RedisObservationStore>();
        for (var i = 0; i < 4; i++) others.Add(await OtherReplicaStoreAsync());
        var opened = 0;
        var taintedAfterOpen = 0;

        await RepeatAsync(async (round, instance) =>
        {
            await Store.OpenAsync(instance, P, null, "opt", force: false);
            using var stop = new CancellationTokenSource();
            var loops = others.Select((other, loop) => StartLoop(async i =>
            {
                try
                {
                    return await other.TaintAsync(instance, (loop + i) % 2 == 0 ? B : C);
                }
                catch (ObservationStoreContentionException)
                {
                    return false;
                }
            }, UnboundedCalls, stop.Token)).ToList();

            ObservationOpenResult? result = null;
            try
            {
                await Task.WhenAll(loops.Select(l => l.Wrote));
                result = await Store.OpenAsync(instance, A, null, "opt", force: true);
            }
            catch (ObservationStoreContentionException)
            {
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(loops.Select(l => l.Done));
            }

            if (result is not { } open) return;
            open.Status.Should().Be(ObservationOpenStatus.Opened);
            opened++;
            var cur = await Db.HashGetAsync(ObservationKeys.Cur(instance), ["openId", "tainted"]);
            ((string?)cur[0]).Should().Be(open.OpenId.ToString(), "round {0}", round);
            if (!string.IsNullOrEmpty(cur[1])) taintedAfterOpen++;
            var marker = (await Db.StreamRangeAsync(ObservationKeys.Stream(instance), open.OpenId.ToString(), "+", 1)).Single();
            Field(marker, "s").Should().Be(A.ToString("N"));
        }, () => Math.Min(Math.Min(opened, taintedAfterOpen), Store.Conflicts) >= RequiredObservations,
            () => $"opened {opened}, opens lost {Store.Conflicts} races, cur tainted again after {taintedAfterOpen} opens",
            minRounds: OpenRaceMinRounds);
    }

    [Fact]
    public async Task An_open_without_a_cursor_retries_rather_than_collide_with_a_concurrent_write_to_the_stream()
    {
        var other = (await OtherConnectionAsync()).GetDatabase();
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        var opened = 0;

        await RepeatAsync(async (round, instance) =>
        {
            var stream = ObservationKeys.Stream(instance);
            await Db.StreamAddAsync(stream, [new("g", "close"), new("s", P.ToString("N"))], $"{future}-1");
            using var stop = new CancellationTokenSource();
            var writes = StartLoop(async i =>
            {
                try
                {
                    await other.StreamAddAsync(stream, [new("g", "close"), new("s", P.ToString("N"))], $"{future}-{i + 2}");
                    return true;
                }
                catch (RedisServerException)
                {
                    await stop.CancelAsync();
                    return false;
                }
            }, WritesPerOrphanRound, stop.Token);

            ObservationOpenResult? result = null;
            try
            {
                await writes.Wrote;
                result = await Store.OpenAsync(instance, A, null, "opt", force: false);
            }
            catch (ObservationStoreContentionException)
            {
            }
            finally
            {
                await stop.CancelAsync();
                await writes.Done;
            }

            if (result is not { } open) return;
            opened++;
            var marker = (await Db.StreamRangeAsync(stream, open.OpenId.ToString(), open.OpenId.ToString())).Single();
            Field(marker, "s").Should().Be(A.ToString("N"), "round {0}", round);
        }, () => opened >= RequiredObservations && Store.Conflicts >= RequiredObservations,
            () => $"opened {opened}, opens aborted {Store.Conflicts} times by the concurrent writes");
    }

    [Fact]
    public async Task Concurrent_trims_facing_an_oversized_checkpoint_keep_the_history_that_fits()
    {
        var other = await OtherReplicaStoreAsync();

        await RepeatAsync(async (round, instance) =>
        {
            var open = await Store.OpenAsync(instance, A, null, "opt", force: false);
            await Store.AppendAsync(instance, A, Enumerable.Range(1, 10).Select(q => Data(q)).ToList(), 10, 8 * MiB);
            (await Store.CheckpointAsync(instance, A, q: 0, open.OpenId, complete: true, new string('x', 1_500_000), 4 * MiB))
                .Should().Be(ObservationCheckpointStatus.Accepted);

            await TogetherAsync(() => Store.TrimAsync(instance, MiB), () => other.TrimAsync(instance, MiB));

            (await Db.StreamLengthAsync(ObservationKeys.Stream(instance))).Should().Be(11, "round {0}", round);
            (await Db.KeyExistsAsync(ObservationKeys.Checkpoint(instance))).Should().BeFalse();
        }, () => Store.Conflicts + other.Conflicts >= RequiredObservations,
            () => $"trims tried to drop an already dropped checkpoint {Store.Conflicts + other.Conflicts} times");
    }

    [Fact]
    public async Task A_checkpoint_racing_a_later_checkpoint_from_another_replica_never_lowers_q()
    {
        var other = await OtherReplicaStoreAsync();

        await RepeatAsync(async (round, instance) =>
        {
            await Store.OpenAsync(instance, A, null, "opt", force: false);
            var appendA = await Store.AppendAsync(instance, A, Enumerable.Range(1, 10).Select(q => Data(q)).ToList(), 10, 8 * MiB);
            await Store.CheckpointAsync(instance, A, q: 10, appendA.Ids[9].Id, complete: true, "{}", 8 * MiB);
            await Store.CloseAsync(instance, A, lastAssignedQ: 10);
            await Store.OpenAsync(instance, B, null, "opt", force: false);
            var appendB = await Store.AppendAsync(instance, B, Enumerable.Range(1, 10).Select(q => Data(q)).ToList(), 10, 8 * MiB);

            await TogetherAsync(
                () => Store.CheckpointAsync(instance, B, q: 5, appendB.Ids[4].Id, complete: true, "{}", 8 * MiB),
                () => other.CheckpointAsync(instance, B, q: 10, appendB.Ids[9].Id, complete: true, "{}", 8 * MiB));

            var checkpoint = (await Store.ReadCheckpointAsync(instance))!;
            checkpoint.SessionId.Should().Be(B);
            checkpoint.Q.Should().Be(10, "round {0}", round);
        }, () => Store.Conflicts + other.Conflicts >= RequiredObservations,
            () => $"checkpoints read one the other replaced {Store.Conflicts + other.Conflicts} times");
    }

    [Fact]
    public async Task No_entry_of_a_superseded_session_lands_after_its_successors_open_marker()
    {
        var other = await OtherReplicaStoreAsync();
        var opened = 0;

        await RepeatAsync(async (round, instance) =>
        {
            await Store.OpenAsync(instance, A, null, "opt", force: false);
            using var stop = new CancellationTokenSource();
            var appends = StartLoop(async i =>
            {
                var q = 2L * i + 2;
                var result = await Store.AppendAsync(instance, A, [Data(q - 1), Data(q)], q, 8 * MiB);
                if (result.Status == ObservationWriteStatus.Ok) return true;
                await stop.CancelAsync();
                return false;
            }, UnboundedCalls, stop.Token);

            ObservationOpenResult? successor = null;
            try
            {
                await appends.Wrote;
                successor = await other.OpenAsync(instance, B, null, "opt", force: true);
            }
            catch (ObservationStoreContentionException)
            {
                await stop.CancelAsync();
            }
            finally
            {
                await appends.Done;
            }

            if (successor is not { } open) return;
            open.Status.Should().Be(ObservationOpenStatus.Opened);
            opened++;
            var entries = await Db.StreamRangeAsync(ObservationKeys.Stream(instance));
            var markerAt = Array.FindIndex(entries, e => (string?)e["g"] == "open" && Field(e, "s") == B.ToString("N"));
            StreamId.Parse((string)entries[markerAt].Id!).Should().Be(open.OpenId);
            entries.Skip(markerAt + 1).Should().NotContain(e => Field(e, "s") == A.ToString("N"), "round {0}", round);
        }, () => opened >= RequiredObservations && Store.Conflicts + other.Conflicts >= RequiredObservations,
            () => $"opened {opened}, appends and opens collided {Store.Conflicts + other.Conflicts} times");
    }

    private async Task RepeatAsync(Func<int, Guid, Task> round, Func<bool> observed, Func<string> observations,
        int minRounds = MinRounds)
    {
        var clock = Stopwatch.StartNew();
        var rounds = 0;
        while (rounds < MaxRounds && clock.Elapsed < MaxDuration && (rounds < minRounds || !observed()))
        {
            var instance = Guid.NewGuid();
            try
            {
                await round(rounds, instance);
            }
            finally
            {
                await Db.KeyDeleteAsync(ObservationKeys.All(instance));
            }

            rounds++;
        }

        output.WriteLine($"{rounds} rounds in {clock.Elapsed}: {observations()}");
        observed().Should().BeTrue("the race must really have happened, but after {0} rounds in {1}: {2}",
            rounds, clock.Elapsed, observations());
    }

    private const int UnboundedCalls = 10_000;

    private static (Task Wrote, Task Done) StartLoop(Func<int, Task<bool>> call, int maxCalls, CancellationToken stop)
    {
        var wrote = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; !stop.IsCancellationRequested && i < maxCalls; i++)
                {
                    if (await call(i)) wrote.TrySetResult();
                    await Task.Yield();
                }
            }
            finally
            {
                wrote.TrySetException(new InvalidOperationException("The competing loop stopped before its first write."));
            }
        }, TestContext.Current.CancellationToken);
        return (wrote.Task, done);
    }

    private static async Task TogetherAsync<T>(Func<Task<T>> first, Func<Task<T>> second)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = Task.Run(async () => { await gate.Task; return await first(); });
        var two = Task.Run(async () => { await gate.Task; return await second(); });
        gate.SetResult();
        await Task.WhenAll(one, two);
    }
}
