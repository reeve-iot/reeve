using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("RedisIntegration")]
public sealed class RedisTelemetryLastValueStoreRedisTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);

    private IConnectionMultiplexer redis = null!;

    public async ValueTask InitializeAsync() => redis = await redisFixture.ConnectAsync();

    public async ValueTask DisposeAsync() => await redis.DisposeAsync();

    [Fact]
    public async Task A_store_can_reclaim_its_own_copy_key_but_a_second_store_cannot()
    {
        var first = Store();
        var second = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), "n:4", "n:5");

        (await first.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().Contain(copy);
        (await first.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().Contain(copy);
        (await second.ClaimAsync([copy], TimeSpan.FromSeconds(3), CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Reclaiming_a_held_copy_key_renews_it_for_the_new_window()
    {
        var a = Store();
        var b = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");

        (await a.ClaimAsync([copy], TimeSpan.FromMilliseconds(200), CancellationToken.None)).Should().Contain(copy);
        (await a.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty(
            "the second claim renewed the first, so the key outlives the first window");
    }

    [Fact]
    public async Task A_held_claim_that_a_peer_takes_before_its_renewal_stays_the_peers()
    {
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");
        var b = Store();
        var c = Store();
        var interleaved = false;
        RedisTelemetryLastValueStore? a = null;
        a = new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), new TestClock(At), NullLogger<RedisTelemetryLastValueStore>.Instance)
        {
            OperationTimeout = TelemetryRedisTestSupport.OperationTimeout,
            BeforeClaimRenewal = async () =>
            {
                if (!interleaved)
                {
                    interleaved = true;
                    await a!.ReleaseAsync([copy], CancellationToken.None);
                    (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
                }
            },
        };

        (await a.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
        (await a.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty(
            "the claim lapsed to B between finding it held and renewing it");

        interleaved.Should().BeTrue();
        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy, "B still holds it");
        (await c.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_released_claim_can_be_taken_by_another_replica()
    {
        var a = Store();
        var b = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");

        (await a.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty();

        await a.ReleaseAsync([copy], CancellationToken.None);

        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
    }

    [Fact]
    public async Task A_claim_that_expired_and_was_taken_by_another_replica_is_not_released_by_the_first()
    {
        var a = Store();
        var b = Store();
        var c = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");

        (await a.ClaimAsync([copy], TimeSpan.FromMilliseconds(100), CancellationToken.None)).Should().Contain(copy);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);

        await a.ReleaseAsync([copy], CancellationToken.None);

        (await c.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty(
            "the claim is B's, and B's reading may still be committing");
    }

    [Fact]
    public async Task A_settled_claim_expires_with_the_dedup_window_it_was_settled_to()
    {
        var a = Store(new SystemClock());
        var b = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");

        (await a.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
        await a.SettleAsync([copy], DateTimeOffset.UtcNow.AddMilliseconds(100), CancellationToken.None);
        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty("the claim still holds");

        await Task.Delay(TimeSpan.FromMilliseconds(300));

        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
    }

    [Fact]
    public async Task A_claim_settled_after_a_slow_commit_expires_at_the_instant_it_was_settled_to()
    {
        var a = Store(new SystemClock());
        var b = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");

        var claimedAt = DateTimeOffset.UtcNow;
        (await a.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        await a.SettleAsync([copy], claimedAt.AddMilliseconds(500), CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(250));

        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy,
            "the dedup window runs from the claim, so a slow commit does not extend it");
    }

    [Fact]
    public async Task A_claim_another_replica_took_is_not_shortened()
    {
        var a = Store(new SystemClock());
        var b = Store();
        var c = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");
        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);

        await a.SettleAsync([copy], DateTimeOffset.UtcNow.AddMilliseconds(50), CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(300));

        (await c.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty(
            "B's batch may still be committing");
    }

    [Fact]
    public async Task A_claim_settled_after_its_window_passed_is_freed_at_once()
    {
        var a = Store(new SystemClock());
        var b = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");
        (await a.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);

        await a.SettleAsync([copy], DateTimeOffset.UtcNow.AddSeconds(-1), CancellationToken.None);

        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);
    }

    [Fact]
    public async Task A_peers_claim_is_kept_when_a_settle_past_its_window_arrives()
    {
        var a = Store(new SystemClock());
        var b = Store();
        var c = Store();
        var copy = new TelemetryCopyKey(new TelemetrySeriesKey(Guid.NewGuid(), "power"), null, "n:5");
        (await b.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().Contain(copy);

        await a.SettleAsync([copy], DateTimeOffset.UtcNow.AddSeconds(-1), CancellationToken.None);

        (await c.ClaimAsync([copy], TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeEmpty(
            "B's batch may still be committing");
    }

    [Fact]
    public async Task A_newer_advance_that_loses_its_first_compare_wins_after_the_re_read()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var peer = Store();
        await peer.AdvanceAsync([new TelemetryAdvance(series, new TelemetryLastValue("n:5", At), Expected: null)], CancellationToken.None);
        var lagging = Store();

        await lagging.AdvanceAsync(
            [new TelemetryAdvance(series, new TelemetryLastValue("n:6", At.AddSeconds(1)), Expected: null)], CancellationToken.None);

        (await peer.ReadAsync([series], CancellationToken.None)).Should().ContainKey(series)
            .WhoseValue.Should().Be(new TelemetryLastValue("n:6", At.AddSeconds(1)));
    }

    [Fact]
    public async Task An_advance_older_than_the_stored_record_leaves_the_newer_record()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var peer = Store();
        await peer.AdvanceAsync([new TelemetryAdvance(series, new TelemetryLastValue("n:6", At.AddSeconds(2)), Expected: null)], CancellationToken.None);
        var lagging = Store();

        await lagging.AdvanceAsync(
            [new TelemetryAdvance(series, new TelemetryLastValue("n:5", At.AddSeconds(1)), Expected: null)], CancellationToken.None);

        (await peer.ReadAsync([series], CancellationToken.None)).Should().ContainKey(series)
            .WhoseValue.Should().Be(new TelemetryLastValue("n:6", At.AddSeconds(2)));
    }

    [Fact]
    public async Task A_return_to_an_earlier_value_is_a_different_claim()
    {
        var a = Store();
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "delta");

        var first = await a.ClaimAsync([new TelemetryCopyKey(series, null, "n:5")], TimeSpan.FromSeconds(30), CancellationToken.None);
        var back = await a.ClaimAsync([new TelemetryCopyKey(series, "n:6", "n:5")], TimeSpan.FromSeconds(30), CancellationToken.None);

        first.Should().HaveCount(1);
        back.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_series_whose_advance_loses_every_race_has_its_record_removed()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var peer = Store();
        await peer.AdvanceAsync([new TelemetryAdvance(series, new TelemetryLastValue("n:5", At), Expected: null)], CancellationToken.None);

        var lagging = new RedisTelemetryLastValueStore(new Lazy<IConnectionMultiplexer>(() => redis), new TestClock(At), NullLogger<RedisTelemetryLastValueStore>.Instance)
        {
            OperationTimeout = TelemetryRedisTestSupport.OperationTimeout,
            MaxAdvanceAttempts = 1,
        };
        await lagging.AdvanceAsync(
            [new TelemetryAdvance(series, new TelemetryLastValue("n:6", At.AddSeconds(1)), Expected: null)], CancellationToken.None);

        (await peer.ReadAsync([series], CancellationToken.None)).Should().BeEmpty(
            "a record still holding 5 would suppress the next 5, though the database last stored 6");
    }

    [Fact]
    public async Task An_advance_whose_record_vanished_under_it_writes_nothing()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var peer = Store();
        await peer.AdvanceAsync([new TelemetryAdvance(series, new TelemetryLastValue("n:6", At.AddSeconds(2)), Expected: null)], CancellationToken.None);

        var lagging = new RedisTelemetryLastValueStore(new Lazy<IConnectionMultiplexer>(() => redis), new TestClock(At), NullLogger<RedisTelemetryLastValueStore>.Instance)
        {
            OperationTimeout = TelemetryRedisTestSupport.OperationTimeout,
            MaxAdvanceAttempts = 3,
            BeforeAdvanceRetry = () => redis.GetDatabase().KeyDeleteAsync(RedisTelemetryLastValueStore.RecordKey(series)),
        };
        await lagging.AdvanceAsync(
            [new TelemetryAdvance(series, new TelemetryLastValue("n:5", At.AddSeconds(1)), Expected: null)], CancellationToken.None);

        (await peer.ReadAsync([series], CancellationToken.None)).Should().BeEmpty(
            "the series has no record, so its next reading is stored rather than judged against a stale value");
    }

    [Fact]
    public async Task Re_storing_the_value_a_record_already_holds_keeps_it_alive()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var store = Store();
        var value = new TelemetryLastValue("n:5", At);
        await store.AdvanceAsync([new TelemetryAdvance(series, value, Expected: null)], CancellationToken.None);

        await redis.GetDatabase().KeyExpireAsync(RedisTelemetryLastValueStore.RecordKey(series), TimeSpan.FromSeconds(30));
        await store.AdvanceAsync([new TelemetryAdvance(series, value, Expected: value)], CancellationToken.None);

        (await redis.GetDatabase().KeyTimeToLiveAsync(RedisTelemetryLastValueStore.RecordKey(series)))
            .Should().BeGreaterThan(TimeSpan.FromHours(1), "a record nothing rewrites expires and stops suppressing repeats");
        (await store.ReadAsync([series], CancellationToken.None)).Should().ContainKey(series).WhoseValue.Should().Be(value);
    }

    [Fact]
    public async Task A_record_rewritten_to_stay_alive_carries_when_it_was_rewritten()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var store = Store();
        var value = new TelemetryLastValue("n:5", At);
        await store.AdvanceAsync([new TelemetryAdvance(series, value, Expected: null)], CancellationToken.None);

        var refreshed = value with { RefreshedAtUtc = At.AddHours(13) };
        await store.AdvanceAsync([new TelemetryAdvance(series, refreshed, Expected: value)], CancellationToken.None);

        (await store.ReadAsync([series], CancellationToken.None)).Should().ContainKey(series).WhoseValue.Should().Be(refreshed);
    }

    [Fact]
    public async Task A_record_a_replica_without_rewrite_instants_wrote_is_read_as_never_rewritten()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        await redis.GetDatabase().StringSetAsync(
            RedisTelemetryLastValueStore.RecordKey(series), $"{At.UtcTicks}|n:5", TimeSpan.FromMinutes(5));

        (await Store().ReadAsync([series], CancellationToken.None)).Should().ContainKey(series)
            .WhoseValue.Should().Be(new TelemetryLastValue("n:5", At));
    }

    [Fact]
    public async Task An_advance_that_wins_keeps_its_record()
    {
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var store = Store();

        await store.AdvanceAsync([new TelemetryAdvance(series, new TelemetryLastValue("n:5", At), Expected: null)], CancellationToken.None);

        (await store.ReadAsync([series], CancellationToken.None)).Should().ContainKey(series)
            .WhoseValue.Should().Be(new TelemetryLastValue("n:5", At));
    }

    private RedisTelemetryLastValueStore Store(ISystemClock? clock = null) =>
        new(new Lazy<IConnectionMultiplexer>(() => redis), clock ?? new TestClock(At), NullLogger<RedisTelemetryLastValueStore>.Instance)
        {
            OperationTimeout = TelemetryRedisTestSupport.OperationTimeout,
        };
}
