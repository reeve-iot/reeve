using AwesomeAssertions;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.BabyMonitor;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("RedisIntegration")]
public sealed class RedisBabyMonitorStateStoreTests(RedisContainerFixture fixture) : IAsyncLifetime
{
    private IConnectionMultiplexer _redis = null!;
    public async ValueTask InitializeAsync() => _redis = await fixture.ConnectAsync();
    public ValueTask DisposeAsync() { _redis.Dispose(); return ValueTask.CompletedTask; }

    [Fact]
    public async Task Initial_conditional_commit_writes_a_readable_state()
    {
        var id = Guid.NewGuid(); var store = new RedisBabyMonitorStateStore(_redis, TimeProvider.System); var rules = new BabyMonitorRules(id, 1, Guid.NewGuid(), new HashSet<string>(), 1, TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(1), null);
        var next = new BabyMonitorStoredState(1, BabyMonitorMachineState.Initial(rules), "0-0", [], Guid.NewGuid());
        (await store.TryCommitAsync(id, null, next, TimeSpan.FromMinutes(2), [], CancellationToken.None)).Should().Be(BabyMonitorCommitOutcome.Committed);
        (await store.ReadAsync(id, CancellationToken.None)).State.Should().BeEquivalentTo(next);
        (await _redis.GetDatabase().KeyTimeToLiveAsync(BabyMonitorRedisKeys.State(id))).Should().NotBeNull();
    }

    [Fact]
    public async Task Contenders_against_one_raw_value_have_one_winner_and_ttl_is_bounded()
    {
        using var contenderA = await fixture.ConnectAsync();
        using var contenderB = await fixture.ConnectAsync();
        var id = Guid.NewGuid(); var raw = "initial";
        await _redis.GetDatabase().StringSetAsync(BabyMonitorRedisKeys.State(id), raw);
        var ttl = TimeSpan.FromMinutes(2);
        var nextA = State(id); var nextB = State(id);
        var results = await Task.WhenAll(
            new RedisBabyMonitorStateStore(contenderA, TimeProvider.System).TryCommitAsync(id, raw, nextA, ttl, [], CancellationToken.None),
            new RedisBabyMonitorStateStore(contenderB, TimeProvider.System).TryCommitAsync(id, raw, nextB, ttl, [], CancellationToken.None));
        results.Count(result => result == BabyMonitorCommitOutcome.Committed).Should().Be(1);
        var winner = results[0] == BabyMonitorCommitOutcome.Committed ? nextA : nextB;
        ((string?)await _redis.GetDatabase().StringGetAsync(BabyMonitorRedisKeys.State(id))).Should().Be(BabyMonitorStateJson.Serialize(winner));
        (await _redis.GetDatabase().KeyTimeToLiveAsync(BabyMonitorRedisKeys.State(id))).Should().BeLessThanOrEqualTo(ttl);
    }

    [Fact]
    public async Task Idle_delete_waits_for_session_index_and_lapsed_commit_removes_only_lapsed_sessions()
    {
        var id = Guid.NewGuid(); var sessionA = Guid.NewGuid(); var sessionB = Guid.NewGuid();
        var db = _redis.GetDatabase(); var stateKey = BabyMonitorRedisKeys.State(id); var streamKey = BabyMonitorRedisKeys.Stream(id);
        await db.StringSetAsync(stateKey, "state"); await db.StreamAddAsync(streamKey, [new("t", "unknown")]);
        await db.HashSetAsync(BabyMonitorRedisKeys.SessionIndex(id),
        [
            new HashEntry(sessionA.ToString("N"), "a"),
            new HashEntry(sessionB.ToString("N"), "b")
        ]);
        var store = new RedisBabyMonitorStateStore(_redis, TimeProvider.System);
        (await store.TryDeleteIdleAsync(id, "state", CancellationToken.None)).Should().BeFalse();
        (await db.KeyExistsAsync(streamKey)).Should().BeTrue();
        var next = State(id);
        (await store.TryCommitAsync(id, "state", next, TimeSpan.FromMinutes(2), [sessionA], CancellationToken.None)).Should().Be(BabyMonitorCommitOutcome.Committed);
        (await db.HashExistsAsync(BabyMonitorRedisKeys.SessionIndex(id), sessionA.ToString("N"))).Should().BeFalse();
        (await db.HashExistsAsync(BabyMonitorRedisKeys.SessionIndex(id), sessionB.ToString("N"))).Should().BeTrue();
        await db.KeyDeleteAsync(BabyMonitorRedisKeys.SessionIndex(id));
        var current = await store.ReadAsync(id, CancellationToken.None);
        (await store.TryDeleteIdleAsync(id, current.Raw, CancellationToken.None)).Should().BeTrue();
        (await db.KeyExistsAsync(stateKey)).Should().BeFalse();
        (await db.KeyExistsAsync(streamKey)).Should().BeFalse();
    }

    [Fact]
    public async Task Commits_and_idle_deletes_need_no_watch_permission()
    {
        var user = $"nowatch-{Guid.NewGuid():N}"; var admin = _redis.GetDatabase();
        await admin.ExecuteAsync("ACL", "SETUSER", user, "on", ">pw", "~*", "&*", "+@all", "-watch");
        try
        {
            var config = ConfigurationOptions.Parse(fixture.ConnectionString); config.User = user; config.Password = "pw"; config.AbortOnConnectFail = false;
            using var limited = await ConnectionMultiplexer.ConnectAsync(config);
            var store = new RedisBabyMonitorStateStore(limited, TimeProvider.System); var id = Guid.NewGuid();
            await admin.ExecuteAsync("ACL", "LOG", "RESET");
            var first = State(id); var second = State(id);
            (await store.TryCommitAsync(id, null, first, TimeSpan.FromMinutes(2), [Guid.NewGuid()], CancellationToken.None)).Should().Be(BabyMonitorCommitOutcome.Committed);
            var raw = (await store.ReadAsync(id, CancellationToken.None)).Raw;
            (await store.TryCommitAsync(id, raw, second, TimeSpan.FromMinutes(2), [], CancellationToken.None)).Should().Be(BabyMonitorCommitOutcome.Committed);
            (await store.TryDeleteIdleAsync(Guid.NewGuid(), null, CancellationToken.None)).Should().BeFalse();
            ((RedisResult[])(await admin.ExecuteAsync("ACL", "LOG"))!).Should().BeEmpty("neither a commit nor an idle delete of an empty profile sends WATCH");
            ((string?)await admin.StringGetAsync(BabyMonitorRedisKeys.State(id))).Should().Be(BabyMonitorStateJson.Serialize(second));
        }
        finally { await admin.ExecuteAsync("ACL", "DELUSER", user); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_that_lost_to_another_writer_keeps_the_winner_and_every_live_session(bool expectedRawSet)
    {
        var id = Guid.NewGuid(); var db = _redis.GetDatabase(); var key = BabyMonitorRedisKeys.State(id); var index = BabyMonitorRedisKeys.SessionIndex(id);
        var live = Guid.NewGuid(); var lapsed = Guid.NewGuid();
        await db.HashSetAsync(index, [new HashEntry(live.ToString("N"), "l"), new HashEntry(lapsed.ToString("N"), "x")]);
        await db.StringSetAsync(key, "winner");
        var store = new RedisBabyMonitorStateStore(_redis, TimeProvider.System);

        var outcome = await store.TryCommitAsync(id, expectedRawSet ? "read-earlier" : null, State(id), TimeSpan.FromMinutes(2), [lapsed], CancellationToken.None);

        outcome.Should().Be(BabyMonitorCommitOutcome.Lost);
        ((string?)await db.StringGetAsync(key)).Should().Be("winner");
        (await db.HashExistsAsync(index, live.ToString("N"))).Should().BeTrue();
        (await db.HashExistsAsync(index, lapsed.ToString("N"))).Should().BeFalse("a lapsed session cannot come back, so the lost commit may drop it");
    }

    [Fact]
    public async Task A_commit_against_an_expired_state_is_lost_and_creates_nothing()
    {
        var id = Guid.NewGuid(); var db = _redis.GetDatabase();

        var outcome = await new RedisBabyMonitorStateStore(_redis, TimeProvider.System).TryCommitAsync(id, "read-earlier", State(id), TimeSpan.FromMinutes(2), [], CancellationToken.None);

        outcome.Should().Be(BabyMonitorCommitOutcome.Lost);
        (await db.KeyExistsAsync(BabyMonitorRedisKeys.State(id))).Should().BeFalse();
    }

    [Fact]
    public async Task Idle_delete_of_a_profile_without_state_keeps_a_stream_while_a_session_index_exists()
    {
        var id = Guid.NewGuid(); var db = _redis.GetDatabase(); var streamKey = BabyMonitorRedisKeys.Stream(id);
        await db.StreamAddAsync(streamKey, [new("t", "unknown")]);
        await db.HashSetAsync(BabyMonitorRedisKeys.SessionIndex(id), [new HashEntry(Guid.NewGuid().ToString("N"), "s")]);

        (await new RedisBabyMonitorStateStore(_redis, TimeProvider.System).TryDeleteIdleAsync(id, null, CancellationToken.None)).Should().BeFalse();

        (await db.KeyExistsAsync(streamKey)).Should().BeTrue();
    }

    [Fact]
    public async Task Idle_delete_of_a_profile_without_state_removes_an_unwatched_stream()
    {
        var id = Guid.NewGuid(); var db = _redis.GetDatabase(); var streamKey = BabyMonitorRedisKeys.Stream(id);
        await db.StreamAddAsync(streamKey, [new("t", "unknown")]);

        (await new RedisBabyMonitorStateStore(_redis, TimeProvider.System).TryDeleteIdleAsync(id, null, CancellationToken.None)).Should().BeTrue();

        (await db.KeyExistsAsync(streamKey)).Should().BeFalse();
    }

    [Fact]
    public async Task Idle_delete_of_a_state_without_a_stream_still_removes_the_state()
    {
        var id = Guid.NewGuid(); var db = _redis.GetDatabase(); var key = BabyMonitorRedisKeys.State(id);
        await db.StringSetAsync(key, "state");

        (await new RedisBabyMonitorStateStore(_redis, TimeProvider.System).TryDeleteIdleAsync(id, "state", CancellationToken.None)).Should().BeTrue();

        (await db.KeyExistsAsync(key)).Should().BeFalse();
    }

    private static BabyMonitorStoredState State(Guid id)
    {
        var rules = new BabyMonitorRules(id, 1, Guid.NewGuid(), new HashSet<string>(), 1, TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(1), null);
        return new(1, BabyMonitorMachineState.Initial(rules), "0-0", [], Guid.NewGuid());
    }
}
