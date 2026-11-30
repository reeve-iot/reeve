using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.RateLimiting;

[Collection("RedisIntegration")]
public sealed class RedisStorageTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;
    private RedisRateLimitStorage _storage = null!;

    public RedisStorageTests(RedisContainerFixture redisFixture)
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
    public async Task Redis_first_N_permits_succeed_and_Nplus1_fails()
    {
        var key = $"ratelimit:probe:roundtrip:{Guid.NewGuid():N}";
        const int limit = 5;
        var window = TimeSpan.FromMinutes(1);

        for (var i = 1; i <= limit; i++)
        {
            var result = await _storage.TryAcquireAsync(key, limit, window);
            result.Allowed.Should().BeTrue($"permit #{i} of {limit} must succeed");
            result.Count.Should().Be(i);
            result.RetryAfter.Should().Be(TimeSpan.Zero);
        }

        var rejected = await _storage.TryAcquireAsync(key, limit, window);
        rejected.Allowed.Should().BeFalse("the (N+1)th permit must be rejected");
        rejected.Count.Should().Be(limit + 1);
        rejected.RetryAfter.Should().BeGreaterThan(TimeSpan.Zero)
            .And.BeLessThanOrEqualTo(window);
    }

    [Fact]
    public async Task Redis_counter_resets_after_window_elapses()
    {
        var key = $"ratelimit:probe:reset:{Guid.NewGuid():N}";
        var shortWindow = TimeSpan.FromMilliseconds(600);

        await _storage.TryAcquireAsync(key, permitLimit: 1, shortWindow);
        (await _storage.TryAcquireAsync(key, permitLimit: 1, shortWindow)).Allowed.Should().BeFalse();

        await Task.Delay(shortWindow + TimeSpan.FromMilliseconds(400));

        var reset = await _storage.TryAcquireAsync(key, permitLimit: 1, shortWindow);
        reset.Allowed.Should().BeTrue("the counter must reset after the Redis key TTL elapses");
        reset.Count.Should().Be(1);
    }

    [Fact]
    public async Task Redis_two_distinct_partition_keys_have_independent_counters()
    {
        var nonce = Guid.NewGuid().ToString("N");
        var keyAlice = $"ratelimit:probe:partition-alice:{nonce}";
        var keyBob = $"ratelimit:probe:partition-bob:{nonce}";
        const int limit = 2;
        var window = TimeSpan.FromMinutes(1);

        for (var i = 0; i < limit; i++)
        {
            (await _storage.TryAcquireAsync(keyAlice, limit, window)).Allowed.Should().BeTrue();
        }
        (await _storage.TryAcquireAsync(keyAlice, limit, window)).Allowed.Should().BeFalse();

        var bobAllowed = await _storage.TryAcquireAsync(keyBob, limit, window);
        bobAllowed.Allowed.Should().BeTrue("bob lives in an independent partition");
        bobAllowed.Count.Should().Be(1);
    }

    [Fact]
    public async Task Redis_pat_create_and_discovery_scan_counters_do_not_collide()
    {
        var nonce = Guid.NewGuid().ToString("N");
        var options = new RateLimitingStorageOptions
        {
            KeyPrefix = $"ratelimit-probe-{nonce}",
        };
        const string userId = "shared-user-id";
        const int limit = 3;
        var window = TimeSpan.FromMinutes(1);

        var patKey = $"{options.KeyPrefix}:pat-create:{userId}";
        var scanKey = $"{options.KeyPrefix}:discovery-scan:{userId}";

        for (var i = 0; i < limit; i++)
        {
            (await _storage.TryAcquireAsync(patKey, limit, window)).Allowed.Should().BeTrue();
        }
        (await _storage.TryAcquireAsync(patKey, limit, window)).Allowed.Should().BeFalse(
            "pat-create budget exhausted for the user");

        for (var i = 1; i <= limit; i++)
        {
            var ok = await _storage.TryAcquireAsync(scanKey, limit, window);
            ok.Allowed.Should().BeTrue(
                "discovery-scan must not share a Redis counter with pat-create for the same user");
            ok.Count.Should().Be(i);
        }
    }

    [Fact]
    public async Task Redis_atomic_increment_under_50plus_concurrent_requests_is_exact()
    {
        var key = $"ratelimit:probe:atomicity:{Guid.NewGuid():N}";
        const int parallel = 64;
        const int budget = 7;
        var window = TimeSpan.FromMinutes(1);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, parallel)
            .Select(async _ =>
            {
                await gate.Task;
                return await _storage.TryAcquireAsync(key, budget, window);
            })
            .ToArray();
        gate.SetResult();

        var results = await Task.WhenAll(tasks);

        results.Count(r => r.Allowed).Should().Be(budget,
            $"exactly {budget} of {parallel} concurrent attempts must succeed");
        results.Count(r => !r.Allowed).Should().Be(parallel - budget);
        results.Max(r => r.Count).Should().Be(parallel,
            "the final counter must equal the total number of attempts (no lost updates)");

        var finalCount = (long)await _multiplexer.GetDatabase().StringGetAsync(key);
        finalCount.Should().Be(parallel,
            "the Redis counter must reflect every increment under contention");
    }

    [Fact]
    public async Task Redis_PEXPIRE_is_set_on_first_INCR_and_not_refreshed_by_subsequent_calls()
    {
        var key = $"ratelimit:probe:expiry:{Guid.NewGuid():N}";
        var window = TimeSpan.FromMinutes(2);

        await _storage.TryAcquireAsync(key, 10, window);

        var ttlAfterFirst = await _multiplexer.GetDatabase().KeyTimeToLiveAsync(key);
        ttlAfterFirst.Should().NotBeNull("the first INCR must set PEXPIRE");
        ttlAfterFirst!.Value.Should().BeGreaterThan(TimeSpan.FromMinutes(1))
            .And.BeLessThanOrEqualTo(window);

        await Task.Delay(200);
        await _storage.TryAcquireAsync(key, 10, window);

        var ttlAfterSecond = await _multiplexer.GetDatabase().KeyTimeToLiveAsync(key);
        ttlAfterSecond.Should().NotBeNull();
        ttlAfterSecond!.Value.Should().BeLessThan(ttlAfterFirst.Value,
            "the fixed-window TTL must not be refreshed by subsequent INCRs");
    }

    [Fact]
    public async Task Redis_two_independent_storage_instances_share_a_single_counter()
    {
        var key = $"ratelimit:probe:multi-replica:{Guid.NewGuid():N}";
        const int limit = 4;
        var window = TimeSpan.FromMinutes(1);

        var multiplexerB = await _redisFixture.ConnectAsync();
        try
        {
            var storageReplicaB = new RedisRateLimitStorage(multiplexerB);

            (await _storage.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();
            (await _storage.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();
            (await storageReplicaB.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();
            (await storageReplicaB.TryAcquireAsync(key, limit, window)).Allowed.Should().BeTrue();

            (await _storage.TryAcquireAsync(key, limit, window)).Allowed.Should().BeFalse(
                "replica A must observe replica B's increments via the shared Redis counter");
            (await storageReplicaB.TryAcquireAsync(key, limit, window)).Allowed.Should().BeFalse(
                "replica B must observe replica A's increments via the shared Redis counter");
        }
        finally
        {
            multiplexerB.Dispose();
        }
    }
}
