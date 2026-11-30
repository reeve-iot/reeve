using AwesomeAssertions;
using Reeve.Infrastructure.RateLimiting;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.RateLimiting;

[Collection("RedisIntegration")]
public sealed class RedisRateLimitStorageTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;
    private RedisRateLimitStorage _storage = null!;

    public RedisRateLimitStorageTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _multiplexer = await _redisFixture.ConnectAsync();
        _storage = new RedisRateLimitStorage(_multiplexer);
    }

    public ValueTask DisposeAsync()
    {
        _multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task TryAcquireAsync_allows_up_to_permit_limit_then_rejects()
    {
        var key = $"ratelimit:test:roundtrip:{Guid.NewGuid():N}";
        const int limit = 3;
        var window = TimeSpan.FromMinutes(1);

        for (var i = 1; i <= limit; i++)
        {
            var result = await _storage.TryAcquireAsync(key, limit, window);
            result.Allowed.Should().BeTrue();
            result.Count.Should().Be(i);
            result.RetryAfter.Should().Be(TimeSpan.Zero);
        }

        var rejected = await _storage.TryAcquireAsync(key, limit, window);
        rejected.Allowed.Should().BeFalse();
        rejected.Count.Should().Be(limit + 1);
        rejected.RetryAfter.Should().BeGreaterThan(TimeSpan.Zero)
            .And.BeLessThanOrEqualTo(window);
    }

    [Fact]
    public async Task TryAcquireAsync_sets_expiry_on_first_increment_only()
    {
        var key = $"ratelimit:test:expiry:{Guid.NewGuid():N}";
        var window = TimeSpan.FromMinutes(5);

        await _storage.TryAcquireAsync(key, 10, window);

        var ttlAfterFirst = await _multiplexer.GetDatabase().KeyTimeToLiveAsync(key);
        ttlAfterFirst.Should().NotBeNull();
        ttlAfterFirst!.Value.Should().BeGreaterThan(TimeSpan.FromMinutes(4))
            .And.BeLessThanOrEqualTo(window);

        await Task.Delay(150);
        await _storage.TryAcquireAsync(key, 10, window);

        var ttlAfterSecond = await _multiplexer.GetDatabase().KeyTimeToLiveAsync(key);
        ttlAfterSecond.Should().NotBeNull();
        ttlAfterSecond!.Value.Should().BeLessThan(ttlAfterFirst.Value);
    }

    [Fact]
    public async Task A_counter_without_an_expiry_gets_one_on_the_next_acquire()
    {
        var key = $"ratelimit:test:persisted:{Guid.NewGuid():N}";
        var window = TimeSpan.FromMinutes(5);
        var db = _multiplexer.GetDatabase();

        await _storage.TryAcquireAsync(key, 1, window);
        await db.KeyPersistAsync(key);

        var rejected = await _storage.TryAcquireAsync(key, 1, window);

        rejected.Allowed.Should().BeFalse();
        var ttl = await db.KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull("the counter must expire so the partition is let back in after one window");
        ttl!.Value.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(window);
        rejected.RetryAfter.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(window);
    }

    [Fact]
    public async Task TryAcquireAsync_resets_after_window_elapses()
    {
        var key = $"ratelimit:test:reset:{Guid.NewGuid():N}";
        var shortWindow = TimeSpan.FromMilliseconds(500);

        await _storage.TryAcquireAsync(key, permitLimit: 1, shortWindow);
        var blocked = await _storage.TryAcquireAsync(key, permitLimit: 1, shortWindow);
        blocked.Allowed.Should().BeFalse();

        await Task.Delay(shortWindow + TimeSpan.FromMilliseconds(400));

        var afterReset = await _storage.TryAcquireAsync(key, permitLimit: 1, shortWindow);
        afterReset.Allowed.Should().BeTrue();
        afterReset.Count.Should().Be(1);
    }

    [Fact]
    public async Task TryAcquireAsync_partitions_by_key()
    {
        var nonce = Guid.NewGuid().ToString("N");
        var keyA = $"ratelimit:test:partition-a:{nonce}";
        var keyB = $"ratelimit:test:partition-b:{nonce}";
        const int limit = 2;
        var window = TimeSpan.FromMinutes(1);

        for (var i = 0; i < limit; i++)
        {
            (await _storage.TryAcquireAsync(keyA, limit, window)).Allowed.Should().BeTrue();
        }

        (await _storage.TryAcquireAsync(keyA, limit, window)).Allowed.Should().BeFalse();
        (await _storage.TryAcquireAsync(keyB, limit, window)).Allowed.Should().BeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_under_contention_grants_exactly_permit_limit_successes()
    {
        var key = $"ratelimit:test:contention:{Guid.NewGuid():N}";
        const int parallel = 32;
        const int budget = 5;
        var window = TimeSpan.FromMinutes(1);

        var tasks = Enumerable.Range(0, parallel)
            .Select(_ => Task.Run(async () => await _storage.TryAcquireAsync(key, budget, window)))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        results.Count(r => r.Allowed).Should().Be(budget);
        results.Count(r => !r.Allowed).Should().Be(parallel - budget);
        results.Max(r => r.Count).Should().Be(parallel);
    }

    [Fact]
    public async Task TryAcquireAsync_shares_counter_across_independent_storage_instances()
    {
        var key = $"ratelimit:test:shared:{Guid.NewGuid():N}";
        const int limit = 4;
        var window = TimeSpan.FromMinutes(1);

        var multiplexerB = await _redisFixture.ConnectAsync();
        try
        {
            var storageB = new RedisRateLimitStorage(multiplexerB);

            (await _storage.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();
            (await _storage.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();
            (await storageB.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();
            (await storageB.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();

            (await _storage.TryAcquireAsync(key, limit, window)).Allowed.Should().BeFalse();
        }
        finally
        {
            multiplexerB.Dispose();
        }
    }

    [Fact]
    public async Task TryAcquireAsync_rejects_invalid_inputs()
    {
        await FluentActions.Awaiting(() => _storage.TryAcquireAsync("", 5, TimeSpan.FromMinutes(1)))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => _storage.TryAcquireAsync("k", 0, TimeSpan.FromMinutes(1)))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => _storage.TryAcquireAsync("k", 5, TimeSpan.Zero))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task A_released_permit_can_be_taken_again_inside_the_window()
    {
        var key = $"ratelimit:test:release:{Guid.NewGuid():N}";
        await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(1));

        await _storage.ReleaseAsync(key);

        (await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeTrue();
    }

    [Fact]
    public async Task A_release_does_not_move_the_windows_end()
    {
        var key = $"ratelimit:test:release-end:{Guid.NewGuid():N}";
        var db = _multiplexer.GetDatabase();
        await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(5));
        await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(5));
        var before = await db.KeyTimeToLiveAsync(key);
        await Task.Delay(150);

        await _storage.ReleaseAsync(key);

        var after = await db.KeyTimeToLiveAsync(key);
        after.Should().NotBeNull("a release keeps the window's expiry");
        after!.Value.Should().BeLessThan(before!.Value);
    }

    [Fact]
    public async Task A_release_without_a_running_window_creates_no_counter()
    {
        var key = $"ratelimit:test:release-none:{Guid.NewGuid():N}";

        await _storage.ReleaseAsync(key);

        (await _multiplexer.GetDatabase().KeyExistsAsync(key)).Should().BeFalse();
        var first = await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(1));
        first.Count.Should().Be(1);
        (await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeFalse();
    }

    [Fact]
    public async Task More_releases_than_acquires_never_take_the_counter_below_zero()
    {
        var key = $"ratelimit:test:release-floor:{Guid.NewGuid():N}";
        await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(1));
        await _storage.ReleaseAsync(key);
        await _storage.ReleaseAsync(key);

        await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(1));

        (await _storage.TryAcquireAsync(key, 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeFalse();
    }
}
