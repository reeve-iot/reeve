using System.Collections.Concurrent;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDistributedCacheTests
{
    [Fact]
    public async Task Set_then_get_round_trips_within_namespace()
    {
        var (cache, db) = NewCache(Guid.Parse("11111111-1111-1111-1111-111111111111"));

        await cache.SetAsync("k", "v", TimeSpan.FromMinutes(5), CancellationToken.None);
        (await cache.GetAsync("k", CancellationToken.None)).Should().Be("v");

        db.AssertKeyPrefixed("plugin:11111111-1111-1111-1111-111111111111:k");
    }

    [Fact]
    public async Task Ttl_is_clamped_to_30_days()
    {
        var (cache, db) = NewCache(Guid.NewGuid());

        await cache.SetAsync("k", "v", TimeSpan.FromDays(365), CancellationToken.None);

        db.LastTtl.Should().NotBeNull();
        db.LastTtl!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task Get_returns_null_for_an_absent_key()
    {
        var (cache, _) = NewCache(Guid.NewGuid());
        (await cache.GetAsync("missing", CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task An_entry_without_a_positive_ttl_still_expires_at_the_maximum(int? ttlSeconds)
    {
        var (cache, db) = NewCache(Guid.NewGuid());
        TimeSpan? ttl = ttlSeconds is { } s ? TimeSpan.FromSeconds(s) : null;

        await cache.SetAsync("k", "v", ttl, CancellationToken.None);

        db.LastTtl.Should().Be(TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task A_ttl_below_the_maximum_is_kept()
    {
        var (cache, db) = NewCache(Guid.NewGuid());

        await cache.SetAsync("k", "v", TimeSpan.FromMinutes(5), CancellationToken.None);

        db.LastTtl.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Get_delete_returns_the_value_and_removes_the_key()
    {
        var (cache, _) = NewCache(Guid.NewGuid());
        await cache.SetAsync("k", "v", null, CancellationToken.None);

        (await cache.GetDeleteAsync("k", CancellationToken.None)).Should().Be("v");
        (await cache.GetAsync("k", CancellationToken.None)).Should().BeNull("the key was deleted by get-delete");
    }

    [Fact]
    public async Task Two_instances_cannot_see_each_others_keys()
    {
        var db = new RecordingDb();
        var a = new PluginDistributedCache(db.AsConnection(), Guid.NewGuid());
        var b = new PluginDistributedCache(db.AsConnection(), Guid.NewGuid());

        await a.SetAsync("shared", "from-a", null, CancellationToken.None);

        (await b.GetAsync("shared", CancellationToken.None)).Should().BeNull();
        (await a.GetAsync("shared", CancellationToken.None)).Should().Be("from-a");
    }

    [Fact]
    public async Task Try_set_writes_and_reports_that_it_won_when_the_key_is_absent()
    {
        var (cache, _) = NewCache(Guid.NewGuid());

        (await cache.TrySetAsync("k", "mine", null, CancellationToken.None)).Should().BeTrue();
        (await cache.GetAsync("k", CancellationToken.None)).Should().Be("mine");
    }

    [Fact]
    public async Task Try_set_leaves_an_existing_value_alone_and_reports_that_it_lost()
    {
        var (cache, _) = NewCache(Guid.NewGuid());
        await cache.SetAsync("k", "first", null, CancellationToken.None);

        (await cache.TrySetAsync("k", "second", null, CancellationToken.None)).Should().BeFalse();
        (await cache.GetAsync("k", CancellationToken.None)).Should().Be("first");
    }

    [Fact]
    public async Task Try_set_asks_redis_to_decide_rather_than_reading_first()
    {
        var (cache, db) = NewCache(Guid.NewGuid());

        await cache.TrySetAsync("k", "v", null, CancellationToken.None);

        db.LastWhen.Should().Be(When.NotExists);
    }

    [Fact]
    public async Task Try_set_clamps_ttl_to_30_days()
    {
        var (cache, db) = NewCache(Guid.NewGuid());

        await cache.TrySetAsync("k", "v", TimeSpan.FromDays(365), CancellationToken.None);

        db.LastTtl.Should().NotBeNull();
        db.LastTtl!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task Try_set_is_namespaced_like_every_other_op()
    {
        var db = new RecordingDb();
        var a = new PluginDistributedCache(db.AsConnection(), Guid.NewGuid());
        var b = new PluginDistributedCache(db.AsConnection(), Guid.NewGuid());

        (await a.TrySetAsync("shared", "from-a", null, CancellationToken.None)).Should().BeTrue();
        (await b.TrySetAsync("shared", "from-b", null, CancellationToken.None))
            .Should().BeTrue("a peer instance's key is a different key, so it cannot lose to it");
        (await a.GetAsync("shared", CancellationToken.None)).Should().Be("from-a");
    }

    private static (PluginDistributedCache, RecordingDb) NewCache(Guid instanceId)
    {
        var db = new RecordingDb();
        return (new PluginDistributedCache(db.AsConnection(), instanceId), db);
    }

    private sealed class RecordingDb
    {
        private readonly ConcurrentDictionary<string, string> _store = new(StringComparer.Ordinal);
        private readonly List<string> _setKeys = new();
        private readonly IDatabase _db = Substitute.For<IDatabase>();
        public TimeSpan? LastTtl { get; private set; }
        public When LastWhen { get; private set; } = When.Always;

        public RecordingDb()
        {
            _db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(),
                    Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
                .Returns(ci =>
                {
                    var key = ((RedisKey)ci[0]).ToString();
                    LastWhen = (When)ci[4];
                    if (LastWhen == When.NotExists && _store.ContainsKey(key))
                    {
                        return Task.FromResult(false);
                    }

                    _setKeys.Add(key);
                    LastTtl = (TimeSpan?)ci[2];
                    _store[key] = ((RedisValue)ci[1]).ToString();
                    return Task.FromResult(true);
                });

            _db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(ci => Task.FromResult(
                    _store.TryGetValue(((RedisKey)ci[0]).ToString(), out var v) ? (RedisValue)v : RedisValue.Null));

            _db.StringGetDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(ci =>
                {
                    var found = _store.TryRemove(((RedisKey)ci[0]).ToString(), out var v);
                    return Task.FromResult(found ? (RedisValue)v! : RedisValue.Null);
                });

            _db.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(ci => Task.FromResult(_store.TryRemove(((RedisKey)ci[0]).ToString(), out _)));
        }

        public IConnectionMultiplexer AsConnection()
        {
            var connection = Substitute.For<IConnectionMultiplexer>();
            connection.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(_db);
            return connection;
        }

        public void AssertKeyPrefixed(string expectedKey) =>
            _setKeys.Should().Contain(expectedKey, "the impl must auto-prefix every key with the instance namespace");
    }
}
