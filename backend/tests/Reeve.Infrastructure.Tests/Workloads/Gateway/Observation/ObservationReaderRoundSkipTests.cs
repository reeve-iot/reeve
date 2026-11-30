using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationReaderRoundSkipTests
{
    private static readonly StreamId Open = new(10, 0);
    private static readonly StreamId Later = new(11, 0);
    private static readonly StreamId Fence = new(12, 0);

    [Fact]
    public async Task A_round_reads_only_the_streams_whose_cursor_moved()
    {
        await using var harness = await RoundHarness.StartAsync(2);
        var (idle, moving) = (harness.Instances[0], harness.Instances[1]);
        await harness.PollAsync();
        harness.StreamReads.Should().BeEquivalentTo(harness.Instances.Select(RoundHarness.StreamKey));

        harness.Cursors[moving] = RoundHarness.CursorFields(harness.Session(moving), Open, Later, harness.Opt);
        await harness.PollAsync();

        harness.StreamReads.Should().BeEquivalentTo([RoundHarness.StreamKey(moving)],
            "the idle instance's cursor still ends where its reader stands");
        harness.Followed(idle).Position.Should().Be(Open);
    }

    [Fact]
    public async Task A_round_of_idle_readers_sends_no_stream_read_at_all()
    {
        await using var harness = await RoundHarness.StartAsync(2);
        await harness.PollAsync();

        await harness.PollAsync();

        harness.StreamReads.Should().BeEmpty();
        harness.Instances.Select(id => harness.Followed(id).Position).Should().AllBeEquivalentTo(Open);
    }

    [Fact]
    public async Task A_reader_that_faulted_in_a_failed_round_recovers_in_a_round_that_skips_its_read()
    {
        await using var harness = await RoundHarness.StartAsync(1);
        var reader = harness.Followed(harness.Instances[0]);
        await harness.PollAsync();
        reader.Availability.Should().Be(ObservationAvailability.Replicated);

        harness.CursorReadsFail = true;
        var failing = () => harness.PollAsync();
        await failing.Should().ThrowAsync<InvalidOperationException>();
        reader.Availability.Should().Be(ObservationAvailability.Unavailable);

        harness.CursorReadsFail = false;
        await harness.PollAsync();

        harness.StreamReads.Should().BeEmpty("the cursor still ends where the reader stands");
        reader.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task A_round_that_skips_a_read_still_publishes_the_cursor_and_clock_it_carried()
    {
        await using var harness = await RoundHarness.StartAsync(1);
        var reader = harness.Followed(harness.Instances[0]);
        await harness.PollAsync();
        var firstPolledAt = reader.Status.PolledAt;
        harness.Advance(TimeSpan.FromSeconds(5));
        harness.RedisMs += 5_000;

        await harness.PollAsync();

        harness.StreamReads.Should().BeEmpty();
        reader.Status.PolledAt.Should().BeGreaterThan(firstPolledAt!.Value);
        reader.LastRedisTime.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(harness.RedisMs));
    }

    [Fact]
    public async Task A_last_id_no_entry_stands_at_costs_one_read_and_then_none_until_the_cursor_moves_again()
    {
        await using var harness = await RoundHarness.StartAsync(1);
        var instance = harness.Instances[0];
        await harness.PollAsync();

        harness.Cursors[instance] = RoundHarness.CursorFields(harness.Session(instance), Open, Fence, harness.Opt);
        await harness.PollAsync();
        harness.StreamReads.Should().HaveCount(1, "the cursor ends past the reader, so the stream is asked once");

        await harness.PollAsync();
        harness.StreamReads.Should().BeEmpty("that read found nothing, and the cursor has not moved since");

        harness.Cursors[instance] = RoundHarness.CursorFields(harness.Session(instance), Open, new StreamId(12, 1), harness.Opt);
        await harness.PollAsync();
        harness.StreamReads.Should().HaveCount(1);
    }

    private sealed class RoundHarness : IAsyncDisposable
    {
        private readonly ObservationReaderService _service;
        private readonly ObservationFollowSet _followSet;
        private readonly ServiceProvider _provider;
        private readonly Dictionary<Guid, Guid> _sessions = [];
        private readonly List<string> _reads = [];
        private readonly Lock _lock = new();
        private readonly TimeProvider _time = new AdvancingTime();

        private RoundHarness(IReadOnlyList<Guid> instances)
        {
            Instances = instances;
            foreach (var id in instances) _sessions[id] = Guid.NewGuid();

            var metrics = ObservationTestTelemetry.Metrics();
            var options = Options.Create(new WorkloadObservationReplicationOptions());
            var store = new RedisObservationStore(Multiplexer(), metrics, NullLogger<RedisObservationStore>.Instance);
            var pluginInstanceId = Guid.NewGuid();
            var consumer = Substitute.For<IAdapterObservationConsumer>();
            consumer.ObservedDataKinds.Returns(new HashSet<string> { "reading" });
            consumer.ObservedTelemetry.Returns(ObservedTelemetry.None);
            var router = Substitute.For<IPluginDataFrameRouter>();
            router.IsInstanceLoaded(pluginInstanceId).Returns(true);
            router.ResolveObservationConsumer(pluginInstanceId).Returns(consumer);
            router.ResolvePluginIncarnation(pluginInstanceId).Returns(new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(consumer), 1));
            var optIn = ObservationOptIn.From(new HashSet<string> { "reading" }, ObservedTelemetry.None, "acme/adapter", "1.0.0");
            var optIns = Substitute.For<IObservationOptInResolver>();
            optIns.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<ObservationOptIn>(optIn));
            optIns.ResolveConsumerAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
                new ValueTask<ObservationConsumerTarget?>(new ObservationConsumerTarget(
                    new Reeve.PluginAbstractions.WorkloadInstanceRef(call.Arg<Guid>(), "wl-1"), pluginInstanceId, 1, consumer)));
            var repository = Substitute.For<IWorkloadInstanceRepository>();
            repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [.. instances.Select(id => WorkloadInstance.Create(id, pluginInstanceId, "acme/adapter", "wl-1",
                    DateTimeOffset.UnixEpoch))]));
            var services = new ServiceCollection();
            services.AddScoped(_ => repository);
            _provider = services.BuildServiceProvider();
            _followSet = new ObservationFollowSet(_provider.GetRequiredService<IServiceScopeFactory>(), router, optIns,
                store, new ObservationLocalSessions(_time), new ObservationDispatchGate(options, _time, metrics,
                    NullLogger<ObservationDispatchGate>.Instance), Substitute.For<IWorkloadSessionRegistry>(), options,
                _time, metrics, NullLoggerFactory.Instance);
            var shares = new ObservationShareProvider(_ => Task.FromResult(1L), options, _time, metrics,
                NullLogger<ObservationShareProvider>.Instance);
            _service = new ObservationReaderService(ObservationReplicationTestMode.Create(true), _followSet, store, shares,
                Substitute.For<IClusterBus>(), options, _time, metrics, NullLogger<ObservationReaderService>.Instance);
            Opt = optIn.Opt;
            foreach (var id in instances) Cursors[id] = CursorFields(_sessions[id], Open, Open, Opt);
        }

        public IReadOnlyList<Guid> Instances { get; }

        public string Opt { get; private set; }

        public Dictionary<Guid, HashEntry[]> Cursors { get; } = [];

        public bool CursorReadsFail { get; set; }

        public long RedisMs { get; set; } = 1_000_000;

        public IReadOnlyList<string> StreamReads
        {
            get { lock (_lock) return [.. _reads]; }
        }

        public static async Task<RoundHarness> StartAsync(int instances)
        {
            var harness = new RoundHarness([.. Enumerable.Range(0, instances).Select(_ => Guid.NewGuid())]);
            await harness._followSet.RefreshAsync(CancellationToken.None);
            return harness;
        }

        public static string StreamKey(Guid instanceId) => (string)ObservationKeys.Stream(instanceId)!;

        public static HashEntry[] CursorFields(Guid session, StreamId openId, StreamId lastId, string opt) =>
        [
            new("s", session.ToString("N")), new("gen", 1), new("openId", openId.ToString()),
            new("lastId", lastId.ToString()), new("maxEntry", 100), new("opt", opt),
        ];

        public Guid Session(Guid instanceId) => _sessions[instanceId];

        public ObservationInstanceReader Followed(Guid instanceId) => _followSet.Find(instanceId)!;

        public void Advance(TimeSpan by) => ((AdvancingTime)_time).Advance(by);

        public async Task PollAsync()
        {
            lock (_lock) _reads.Clear();
            await _service.PollRoundAsync(CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await _followSet.DisposeAsync();
            await _provider.DisposeAsync();
        }

        private IConnectionMultiplexer Multiplexer()
        {
            var batch = Substitute.For<IBatch>();
            batch.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(call =>
            {
                if (CursorReadsFail) return Task.FromException<HashEntry[]>(new InvalidOperationException("Redis is down."));
                var key = (string)call.Arg<RedisKey>()!;
                var found = Cursors.FirstOrDefault(c => key == (string)ObservationKeys.Cur(c.Key)!);
                return Task.FromResult(found.Value ?? []);
            });
            batch.ExecuteAsync("TIME", Arg.Any<object[]>()).Returns(_ => Task.FromResult(RedisResult.Create(
                [RedisResult.Create(RedisMs / 1000, ResultType.Integer), RedisResult.Create(RedisMs % 1000 * 1000, ResultType.Integer)])));
            batch.StreamReadAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<int?>(), Arg.Any<CommandFlags>()).Returns(call =>
            {
                var key = (string)call.Arg<RedisKey>()!;
                lock (_lock) _reads.Add(key);
                var instanceId = Instances.First(id => key == StreamKey(id));
                var after = StreamId.Parse((string)call.Arg<RedisValue>()!);
                return Task.FromResult(after < Open ? new[] { OpenEntry(_sessions[instanceId]) } : []);
            });
            var database = Substitute.For<IDatabase>();
            database.CreateBatch(Arg.Any<object?>()).Returns(batch);
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
            return multiplexer;
        }

        private StreamEntry OpenEntry(Guid session) =>
            new(Open.ToString(), [new("s", session.ToString("N")), new("g", "open"), new("opt", Opt)]);
    }

    private sealed class AdvancingTime : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public override long GetTimestamp() => base.GetTimestamp() + (long)(_offset.TotalSeconds * TimestampFrequency);

        public void Advance(TimeSpan by) => _offset += by;
    }
}
