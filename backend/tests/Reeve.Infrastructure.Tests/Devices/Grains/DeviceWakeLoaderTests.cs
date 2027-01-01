using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Tests.Devices.Grains;

public sealed class DeviceWakeLoaderTests
{
    private const DeviceWakeParts Everything =
        DeviceWakeParts.Sources | DeviceWakeParts.WaitingRuns | DeviceWakeParts.Commands;

    private static readonly Guid First = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();
    private static readonly Guid Third = Guid.NewGuid();

    private readonly HeldQueries queries = new();
    private readonly DeviceWakeLoader loader;

    public DeviceWakeLoaderTests() => loader = new DeviceWakeLoader(queries);

    [Fact]
    public async Task An_ask_while_nothing_loads_starts_a_query_for_that_device()
    {
        var asked = Ask(First);

        var query = await queries.NextAsync();
        query.Asked.Should().Equal(new Dictionary<Guid, DeviceWakeParts> { [First] = Everything });
        loader.WaitingDevices.Should().Be(0);
        query.Answer();
        (await asked).Should().BeSameAs(query.WakeOf(First));
    }

    [Fact]
    public async Task Everyone_who_asks_while_a_query_runs_is_answered_by_the_next_one_together()
    {
        var running = Ask(First);
        var query = await queries.NextAsync();

        var second = Ask(Second);
        var waitingAfterOne = loader.WaitingDevices;
        var third = Ask(Third);
        var waitingAfterTwo = loader.WaitingDevices;
        query.Answer();
        await running;
        var next = await queries.NextAsync();

        waitingAfterOne.Should().Be(1);
        waitingAfterTwo.Should().Be(2);
        next.Asked.Keys.Should().BeEquivalentTo([Second, Third]);
        second.IsCompleted.Should().BeFalse();
        third.IsCompleted.Should().BeFalse();
        next.Answer();
        (await second).Should().BeSameAs(next.WakeOf(Second));
        (await third).Should().BeSameAs(next.WakeOf(Third));
        queries.Started.Should().Be(2);
    }

    [Fact]
    public async Task A_device_that_asks_during_its_own_query_gets_a_second_query()
    {
        var earlier = Ask(First);
        var query = await queries.NextAsync();

        var later = Ask(First);
        query.Answer();
        var answered = await earlier;
        var second = await queries.NextAsync();

        answered.Should().BeSameAs(query.WakeOf(First));
        later.IsCompleted.Should().BeFalse();
        second.Asked.Keys.Should().Equal(First);
        second.Answer();
        (await later).Should().BeSameAs(second.WakeOf(First));
    }

    [Fact]
    public async Task A_finished_query_with_nobody_waiting_leaves_the_loader_idle_and_keeps_no_result()
    {
        var asked = Ask(First);
        var query = await queries.NextAsync();
        query.Answer();
        await asked;

        var again = Ask(First);
        var second = await queries.NextAsync();

        again.IsCompleted.Should().BeFalse();
        second.Asked.Keys.Should().Equal(First);
        second.Answer();
        (await again).Should().BeSameAs(second.WakeOf(First));
    }

    [Fact]
    public async Task A_failed_query_with_nobody_waiting_fails_its_members_and_the_next_ask_queries_again()
    {
        var asked = Ask(First);
        var query = await queries.NextAsync();
        query.Fail();

        await asked.Awaiting(task => task).Should().ThrowAsync<InvalidOperationException>().WithMessage(HeldQuery.Fault);
        var again = Ask(First);
        var second = await queries.NextAsync();

        second.Answer();
        (await again).Should().BeSameAs(second.WakeOf(First));
    }

    [Fact]
    public async Task A_failed_query_fails_exactly_its_members_and_the_next_one_starts()
    {
        var earlier = Ask(First);
        var query = await queries.NextAsync();
        var alike = Ask(First);
        var other = Ask(Second);

        query.Fail();
        await earlier.Awaiting(task => task).Should().ThrowAsync<InvalidOperationException>().WithMessage(HeldQuery.Fault);
        var next = await queries.NextAsync();

        next.Asked.Keys.Should().BeEquivalentTo([First, Second]);
        alike.IsCompleted.Should().BeFalse();
        other.IsCompleted.Should().BeFalse();
        next.Answer();
        (await alike).Should().BeSameAs(next.WakeOf(First));
        (await other).Should().BeSameAs(next.WakeOf(Second));
    }

    [Fact]
    public async Task A_cancelled_activation_ends_only_its_own_wait_for_the_running_query()
    {
        using var cancelled = new CancellationTokenSource();
        var leaving = loader.LoadAsync(First, cancelled.Token);
        var query = await queries.NextAsync();
        var staying = Ask(Second);

        await cancelled.CancelAsync();
        await leaving.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>();
        var stillRunning = queries.Started;
        query.Answer();
        var next = await queries.NextAsync();

        stillRunning.Should().Be(1);
        next.Asked.Keys.Should().Equal(Second);
        next.Answer();
        (await staying).Should().BeSameAs(next.WakeOf(Second));
    }

    [Fact]
    public async Task A_cancelled_activation_ends_only_its_own_wait_for_the_next_query()
    {
        using var cancelled = new CancellationTokenSource();
        var running = Ask(First);
        var query = await queries.NextAsync();
        var leaving = loader.LoadAsync(Second, cancelled.Token);
        var staying = Ask(Third);

        await cancelled.CancelAsync();
        await leaving.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>();
        var waiting = loader.WaitingDevices;
        query.Answer();
        await running;
        var next = await queries.NextAsync();

        waiting.Should().Be(2);
        next.Asked.Keys.Should().BeEquivalentTo([Second, Third]);
        next.Answer();
        (await staying).Should().BeSameAs(next.WakeOf(Third));
    }

    [Fact]
    public async Task One_device_asking_for_sources_and_for_everything_in_one_query_gets_everything_asked()
    {
        var running = Ask(First);
        var query = await queries.NextAsync();
        var sources = loader.LoadSourcesAsync(Second, TestContext.Current.CancellationToken);
        var everything = Ask(Second);
        var only = loader.LoadSourcesAsync(Third, TestContext.Current.CancellationToken);

        query.Answer();
        await running;
        var next = await queries.NextAsync();

        next.Asked.Should().BeEquivalentTo(
            new Dictionary<Guid, DeviceWakeParts> { [Second] = Everything, [Third] = DeviceWakeParts.Sources });
        next.Answer();
        await Task.WhenAll(sources, everything, only);
    }

    [Fact]
    public async Task Many_askers_from_many_threads_are_each_answered_by_a_query_that_started_after_they_asked()
    {
        const int Threads = 32;
        const int AsksOfEach = 200;
        var order = new StampedQueries();
        var stamped = new DeviceWakeLoader(order);
        var devices = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        using var together = new Barrier(Threads);

        var askers = Enumerable.Range(0, Threads).Select(thread => Task.Factory.StartNew(
            async () =>
            {
                together.SignalAndWait(TestContext.Current.CancellationToken);
                var answers = new List<(long AskedAt, Task<DeviceWake> Answer)>(AsksOfEach);
                for (var index = 0; index < AsksOfEach; index++)
                {
                    var askedAt = order.Stamp();
                    answers.Add((askedAt, stamped.LoadAsync(
                        devices[(thread + index) % devices.Length], TestContext.Current.CancellationToken)));
                }

                foreach (var (askedAt, answer) in answers)
                {
                    (await answer).Sources.Should().ContainSingle().Which.StateVersion.Should().BeGreaterThan(askedAt);
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap()).ToArray();
        await Task.WhenAll(askers);

        order.MostAtOnce.Should().Be(1);
    }

    private Task<DeviceWake> Ask(Guid deviceId) => loader.LoadAsync(deviceId, TestContext.Current.CancellationToken);

    private sealed class HeldQueries : IDeviceWakeQuery
    {
        private readonly Channel<HeldQuery> started = Channel.CreateUnbounded<HeldQuery>();
        private int count;

        public int Started => Volatile.Read(ref count);

        public Task<HeldQuery> NextAsync() => started.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask();

        public Task<IReadOnlyDictionary<Guid, DeviceWake>> LoadAsync(IReadOnlyDictionary<Guid, DeviceWakeParts> asked)
        {
            Interlocked.Increment(ref count);
            var query = new HeldQuery(asked);
            started.Writer.TryWrite(query);
            return query.Result;
        }
    }

    private sealed class HeldQuery(IReadOnlyDictionary<Guid, DeviceWakeParts> asked)
    {
        public const string Fault = "the database is away";

        private readonly TaskCompletionSource<IReadOnlyDictionary<Guid, DeviceWake>> result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly Dictionary<Guid, DeviceWake> wakes =
            asked.Keys.ToDictionary(id => id, _ => new DeviceWake([], StoredDeviceRuns.None, []));

        public IReadOnlyDictionary<Guid, DeviceWakeParts> Asked { get; } = asked.ToDictionary();

        public Task<IReadOnlyDictionary<Guid, DeviceWake>> Result => result.Task;

        public DeviceWake WakeOf(Guid deviceId) => wakes[deviceId];

        public void Answer() => result.SetResult(wakes);

        public void Fail() => result.SetException(new InvalidOperationException(Fault));
    }

    private sealed class StampedQueries : IDeviceWakeQuery
    {
        private readonly ConcurrentQueue<int> atOnce = new();
        private long clock;
        private int running;

        public int MostAtOnce => atOnce.Max();

        public long Stamp() => Interlocked.Increment(ref clock);

        public async Task<IReadOnlyDictionary<Guid, DeviceWake>> LoadAsync(IReadOnlyDictionary<Guid, DeviceWakeParts> asked)
        {
            atOnce.Enqueue(Interlocked.Increment(ref running));
            var startedAt = Stamp();
            await Task.Yield();
            var wakes = asked.Keys.ToDictionary(
                id => id,
                id => new DeviceWake([new StoredDeviceSource(id, null, null, null, null, startedAt)], StoredDeviceRuns.None, []));
            Interlocked.Decrement(ref running);
            return wakes;
        }
    }
}
