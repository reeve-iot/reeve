using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class RedisTelemetryLastValueStoreTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);
    private static readonly TelemetrySeriesKey Series = new(Guid.NewGuid(), "power");

    private readonly PrivateMeterFactory meters = new();
    private readonly FailureCounter failures;
    private readonly ILogger<RedisTelemetryLastValueStore> logger = Substitute.For<ILogger<RedisTelemetryLastValueStore>>();
    private readonly TestClock clock = new(At);
    private readonly RedisTelemetryLastValueStore store;

    public RedisTelemetryLastValueStoreTests()
    {
        failures = new FailureCounter(meters);
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>())
            .Throws(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "no connection", null, CommandStatus.Unknown));
        store = new RedisTelemetryLastValueStore(new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters));
    }

    [Fact]
    public async Task Copy_key_keeps_the_existing_bytes_for_a_fixed_copy()
    {
        const string key = "telemetry:copy:00112233445566778899aabbccddeeff:7529ECBC1C19FDE72A948E0356DA4F59";
        var copy = new TelemetryCopyKey(
            new TelemetrySeriesKey(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), "power"), null, "n:5");
        var (claiming, database) = ClaimingStore(_ => RedisValue.Null, renewed: true);

        _ = await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None);

        await database.Received(1).StringSetAndGetAsync(key,
            Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>());

        var (settling, settleDatabase) = ClaimingStore(_ => RedisValue.Null, renewed: true);
        await settling.SettleAsync([copy], At.AddSeconds(3), CancellationToken.None);
        _ = settleDatabase.Received(1).StringSetAsync(key, Arg.Any<RedisValue>(), new Expiration(TimeSpan.FromSeconds(3)),
            Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>());

        var (releasing, releaseDatabase) = ClaimingStore(_ => RedisValue.Null, renewed: true);
        await releasing.ReleaseAsync([copy], CancellationToken.None);
        _ = releaseDatabase.Received(1).StringDeleteAsync(key, Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task An_unreachable_store_reads_as_empty_and_is_counted()
    {
        var read = await store.ReadAsync([Series], CancellationToken.None);

        read.Should().BeEmpty("with no record every reading is appended");
        failures.For("read").Should().Be(1);
    }


    [Fact]
    public async Task A_disconnected_multiplexer_fails_open_without_getting_a_database()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(false);
        var disconnected = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters));

        (await disconnected.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();
        redis.DidNotReceive().GetDatabase(Arg.Any<int>(), Arg.Any<object?>());
    }

    [Fact]
    public async Task A_redis_failure_skips_round_trips_during_the_backoff()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(true);
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>())
            .Throws(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "no connection", null, CommandStatus.Unknown));
        var failing = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters));

        (await failing.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();
        (await failing.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();

        redis.Received(1).GetDatabase(Arg.Any<int>(), Arg.Any<object?>());
        clock.UtcNow += TimeSpan.FromSeconds(5);
        (await failing.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();
        redis.Received(2).GetDatabase(Arg.Any<int>(), Arg.Any<object?>());
    }

    [Fact]
    public async Task Traffic_during_backoff_does_not_keep_redis_disabled()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(true);
        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        database.CreateBatch().Returns(batch);
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(RedisValue.Null));
        var shouldFail = true;
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_ =>
        {
            if (shouldFail)
            {
                throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "offline", null, CommandStatus.Unknown);
            }

            return database;
        });
        var recovering = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters));

        await recovering.ReadAsync([Series], CancellationToken.None);
        for (var second = 1; second <= 10; second++)
        {
            clock.UtcNow += TimeSpan.FromSeconds(1);
            if (second == 5)
            {
                shouldFail = false;
            }

            await recovering.ReadAsync([Series], CancellationToken.None);
            if (second == 5)
            {
                redis.Received(2).GetDatabase(Arg.Any<int>(), Arg.Any<object?>());
            }
        }
    }

    [Fact]
    public async Task A_failed_advance_attempts_to_forget_its_series()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(true);
        var database = Substitute.For<IDatabase>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>())
            .Returns<Task<bool>>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "write failed", null, CommandStatus.Unknown));
        database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);
        var connected = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters));

        await connected.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:5", At), Expected: null)], CancellationToken.None);

        await database.Received(1).KeyDeleteAsync(RedisTelemetryLastValueStore.RecordKey(Series), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task A_skipped_advance_is_forgotten_on_the_next_successful_read()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(true);
        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        var healthy = false;
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_ =>
        {
            if (!healthy)
            {
                throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "offline", null, CommandStatus.Unknown);
            }

            return database;
        });
        database.CreateBatch().Returns(batch);
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>($"{At.UtcTicks}|n:5"));
        database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);
        var recovering = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters));

        await recovering.ReadAsync([Series], CancellationToken.None);
        await recovering.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:6", At), Expected: null)], CancellationToken.None);
        clock.UtcNow += TimeSpan.FromSeconds(5);
        healthy = true;

        (await recovering.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();
        await database.Received(1).KeyDeleteAsync(RedisTelemetryLastValueStore.RecordKey(Series), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task Overflow_forgets_only_records_older_than_the_boundary_once()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        var connected = false;
        redis.IsConnected.Returns(_ => connected);
        var overflow = Enumerable.Range(0, 4097)
            .Select(i => new TelemetryAdvance(new TelemetrySeriesKey(Guid.NewGuid(), $"metric-{i}"), new TelemetryLastValue("n:1", At), null))
            .ToArray();
        var bounded = new RedisTelemetryLastValueStore(new Lazy<IConnectionMultiplexer>(() => redis), clock, logger);
        await bounded.AdvanceAsync(overflow, CancellationToken.None);
        clock.UtcNow += TimeSpan.FromSeconds(6);

        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        database.CreateBatch().Returns(batch);
        var stored = $"{At.AddSeconds(-1).UtcTicks}|n:5";
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(_ => Task.FromResult<RedisValue>(stored));
        database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        connected = true;

        (await bounded.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();
        await database.Received(1).KeyDeleteAsync(RedisTelemetryLastValueStore.RecordKey(Series), Arg.Any<CommandFlags>());

        stored = $"{At.AddSeconds(1).UtcTicks}|n:6";
        (await bounded.ReadAsync([Series], CancellationToken.None)).Should().ContainKey(Series)
            .WhoseValue.Value.Should().Be("n:6");
        await database.Received(1).KeyDeleteAsync(RedisTelemetryLastValueStore.RecordKey(Series), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task Overflow_distrusts_a_record_whose_reading_ran_ahead_of_the_process_clock()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        var connected = false;
        redis.IsConnected.Returns(_ => connected);
        var bounded = new RedisTelemetryLastValueStore(new Lazy<IConnectionMultiplexer>(() => redis), clock, logger);
        await bounded.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:2", At.AddSeconds(95)), null)], CancellationToken.None);
        var filler = Enumerable.Range(0, 4096)
            .Select(i => new TelemetryAdvance(new TelemetrySeriesKey(Guid.NewGuid(), $"metric-{i}"), new TelemetryLastValue("n:1", At), null))
            .ToArray();
        await bounded.AdvanceAsync(filler, CancellationToken.None);
        clock.UtcNow += TimeSpan.FromSeconds(6);

        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        database.CreateBatch().Returns(batch);
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>($"{At.AddSeconds(90).UtcTicks}|n:1"));
        database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        connected = true;

        (await bounded.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty(
            "a device clock ahead of this process dates the stale record after the overflow instant");
        await database.Received(1).KeyDeleteAsync(RedisTelemetryLastValueStore.RecordKey(Series), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task A_series_that_fails_again_is_pruned_a_lifetime_after_its_latest_failure()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        var connected = false;
        redis.IsConnected.Returns(_ => connected);
        var bounded = new RedisTelemetryLastValueStore(new Lazy<IConnectionMultiplexer>(() => redis), clock, logger);
        await bounded.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:6", At), null)], CancellationToken.None);
        clock.UtcNow += RedisTelemetryLastValueStore.RecordLifetime / 2;
        await bounded.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:7", clock.UtcNow), null)], CancellationToken.None);
        clock.UtcNow += RedisTelemetryLastValueStore.RecordLifetime / 2 + TimeSpan.FromSeconds(1);

        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        database.CreateBatch().Returns(batch);
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>($"{clock.UtcNow.UtcTicks}|n:7"));
        database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        connected = true;

        (await bounded.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty(
            "the record behind the second failure has not expired yet");
    }

    [Fact]
    public async Task Pending_forgets_older_than_the_record_lifetime_are_pruned()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        var connected = false;
        redis.IsConnected.Returns(_ => connected);
        var bounded = new RedisTelemetryLastValueStore(new Lazy<IConnectionMultiplexer>(() => redis), clock, logger);
        await bounded.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:6", At), null)], CancellationToken.None);
        clock.UtcNow += RedisTelemetryLastValueStore.RecordLifetime + TimeSpan.FromSeconds(1);

        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        database.CreateBatch().Returns(batch);
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(_ => Task.FromResult<RedisValue>($"{clock.UtcNow.UtcTicks}|n:7"));
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        connected = true;

        (await bounded.ReadAsync([Series], CancellationToken.None)).Should().ContainKey(Series)
            .WhoseValue.Value.Should().Be("n:7");
        await database.DidNotReceive().KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task A_lost_advance_race_counts_without_starting_redis_backoff()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(true);
        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        database.CreateBatch().Returns(batch);
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>($"{At.UtcTicks}|n:5"));
        database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>()).Returns(false);
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(RedisValue.Null));
        database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        var contended = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters))
        {
            MaxAdvanceAttempts = 1,
        };

        await contended.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:6", At), Expected: null)], CancellationToken.None);
        await database.Received(1).KeyDeleteAsync(RedisTelemetryLastValueStore.RecordKey(Series), Arg.Any<CommandFlags>());
        (await contended.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();

        failures.For("advance").Should().Be(1);
        failures.For("read").Should().Be(0);
        redis.Received(2).GetDatabase(Arg.Any<int>(), Arg.Any<object?>());
    }

    [Fact]
    public async Task An_unreachable_store_grants_every_copy_claim_and_is_counted()
    {
        TelemetryCopyKey[] copies = [new(Series, null, "n:5"), new(Series, "n:5", "n:6")];

        var granted = await store.ClaimAsync(copies, TimeSpan.FromSeconds(3), CancellationToken.None);

        granted.Should().BeEquivalentTo(copies, "a reading nobody can prove is a copy is stored");
        failures.For("claim").Should().Be(1);
    }

    [Fact]
    public async Task A_failed_advance_does_not_throw_after_the_rows_committed_and_is_counted()
    {
        var advance = () => store.AdvanceAsync(
            [new TelemetryAdvance(Series, new TelemetryLastValue("n:5", At), Expected: null)], CancellationToken.None);

        await advance.Should().NotThrowAsync();
        failures.For("advance").Should().Be(1);
    }

    [Fact]
    public async Task A_failed_release_does_not_hide_the_commit_failure_behind_it_and_is_counted()
    {
        var release = () => store.ReleaseAsync([new TelemetryCopyKey(Series, null, "n:5")], CancellationToken.None);

        await release.Should().NotThrowAsync();
        failures.For("release").Should().Be(1);
    }

    [Fact]
    public async Task A_sustained_outage_warns_once_per_interval_while_every_failure_is_counted()
    {
        for (var i = 0; i < 5; i++)
        {
            await store.ReadAsync([Series], CancellationToken.None);
        }

        Warnings().Should().Be(1);

        clock.UtcNow += TimeSpan.FromSeconds(30);
        await store.ReadAsync([Series], CancellationToken.None);

        Warnings().Should().Be(1);

        clock.UtcNow += TimeSpan.FromSeconds(31);
        await store.ReadAsync([Series], CancellationToken.None);

        Warnings().Should().Be(2);
        failures.For("read").Should().Be(7);
    }

    [Fact]
    public async Task A_free_copy_key_is_granted_without_a_renewal()
    {
        var (claiming, database) = ClaimingStore(_ => RedisValue.Null, renewed: true);
        var copy = new TelemetryCopyKey(Series, null, "n:5");

        (await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().Contain(copy);

        _ = database.DidNotReceive().StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task A_copy_key_a_peer_holds_is_refused_and_left_alone()
    {
        var (claiming, database) = ClaimingStore(_ => "peer-token", renewed: true);
        var copy = new TelemetryCopyKey(Series, null, "n:5");

        (await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().BeEmpty();

        _ = database.DidNotReceive().StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>());
        failures.For("claim").Should().Be(0);
    }

    [Fact]
    public async Task A_copy_key_this_process_holds_is_granted_again_and_renewed_for_the_new_window()
    {
        var (claiming, database) = ClaimingStore(own => own, renewed: true);
        var copy = new TelemetryCopyKey(Series, null, "n:5");

        (await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().Contain(copy);

        _ = database.Received(1).StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), new Expiration(TimeSpan.FromSeconds(3)),
            Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task A_held_claim_that_a_peer_takes_before_its_renewal_is_refused()
    {
        var attempts = 0;
        var (claiming, _) = ClaimingStore(own => ++attempts == 1 ? own : "peer-token", renewed: false);
        var copy = new TelemetryCopyKey(Series, null, "n:5");

        (await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().BeEmpty(
            "the claim lapsed and the peer that took it stores the reading");

        attempts.Should().Be(2);
        failures.For("claim").Should().Be(0);
    }

    [Fact]
    public async Task A_held_claim_that_lapses_before_its_renewal_is_taken_anew()
    {
        var attempts = 0;
        var (claiming, _) = ClaimingStore(own => ++attempts == 1 ? own : RedisValue.Null, renewed: false);
        var copy = new TelemetryCopyKey(Series, null, "n:5");

        (await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().Contain(copy);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_renewal_check_that_keeps_failing_on_a_held_claim_grants_it_and_is_counted()
    {
        var attempts = 0;
        var (claiming, _) = ClaimingStore(own =>
        {
            attempts++;
            return own;
        }, renewed: false);
        var copy = new TelemetryCopyKey(Series, null, "n:5");

        (await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().Contain(copy,
            "the key still holds this process's token, so only the check failed, and a claim fails open");

        attempts.Should().Be(2);
        failures.For("claim").Should().Be(1);
        (await claiming.ReadAsync([Series], CancellationToken.None)).Should().BeEmpty();
        failures.For("read").Should().Be(0, "a failed renewal check does not start the Redis backoff");
    }

    [Fact]
    public async Task Renewal_settle_and_release_are_conditioned_on_this_processs_own_token()
    {
        var (claiming, database) = ClaimingStore(own => own, renewed: true);
        var copy = new TelemetryCopyKey(Series, null, "n:5");

        await claiming.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None);
        await claiming.SettleAsync([copy], At.AddSeconds(3), CancellationToken.None);
        await claiming.SettleAsync([copy], At.AddSeconds(-1), CancellationToken.None);
        await claiming.ReleaseAsync([copy], CancellationToken.None);

        var token = (RedisValue)database.ReceivedCalls()
            .First(call => call.GetMethodInfo().Name == nameof(IDatabase.StringSetAndGetAsync)).GetArguments()[1]!;
        var own = ValueCondition.Equal(token);
        _ = database.Received(2).StringSetAsync(Arg.Any<RedisKey>(), token, Arg.Any<Expiration>(), own, Arg.Any<CommandFlags>());
        _ = database.Received(2).StringDeleteAsync(Arg.Any<RedisKey>(), own, Arg.Any<CommandFlags>());
        _ = database.DidNotReceive().StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(),
            Arg.Is<ValueCondition>(condition => !condition.Equals(own)), Arg.Any<CommandFlags>());
    }

    private (RedisTelemetryLastValueStore Store, IDatabase Database) ClaimingStore(
        Func<RedisValue, RedisValue> holder, bool renewed)
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(true);
        var database = Substitute.For<IDatabase>();
        var batch = Substitute.For<IBatch>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        database.CreateBatch(Arg.Any<object?>()).Returns(batch);
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(RedisValue.Null));
        database.StringSetAndGetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(),
                Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(call => Task.FromResult(holder(call.ArgAt<RedisValue>(1))));
        database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>()).Returns(renewed);
        database.StringDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>()).Returns(true);
        var claiming = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock, logger, new DomainMetrics(meters))
        {
            MaxClaimAttempts = 2,
        };
        return (claiming, database);
    }

    public void Dispose()
    {
        failures.Dispose();
        meters.Dispose();
    }

    private int Warnings() => logger.ReceivedCalls()
        .Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning);

    private sealed class PrivateMeterFactory : IMeterFactory
    {
        private readonly List<Meter> created = [];

        public IReadOnlyList<Meter> Created => created;

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            created.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in created)
            {
                meter.Dispose();
            }
        }
    }

    private sealed class FailureCounter : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly Dictionary<string, long> byOperation = [];

        public FailureCounter(PrivateMeterFactory meters)
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "reeve_telemetry_dedup_store_failures_total" && meters.Created.Contains(instrument.Meter))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var operation = "";
                foreach (var tag in tags)
                {
                    if (tag.Key == "operation")
                    {
                        operation = tag.Value as string ?? "";
                    }
                }

                lock (byOperation)
                {
                    byOperation[operation] = byOperation.GetValueOrDefault(operation) + value;
                }
            });
            listener.Start();
        }

        public long For(string operation)
        {
            lock (byOperation)
            {
                return byOperation.GetValueOrDefault(operation);
            }
        }

        public void Dispose() => listener.Dispose();
    }
}
