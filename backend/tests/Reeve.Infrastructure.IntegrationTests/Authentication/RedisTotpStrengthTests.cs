using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class RedisTotpStrengthTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;

    public RedisTotpStrengthTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _multiplexer = await _redisFixture.ConnectAsync();
    }

    public ValueTask DisposeAsync()
    {
        _multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    private RedisTotpChallengeStore CreateStore() =>
        new(_multiplexer, NullLogger<RedisTotpChallengeStore>.Instance);

    private IDatabase Db => _multiplexer.GetDatabase();

    private IServer GetServer()
    {
        var endpoint = _multiplexer.GetEndPoints().First();
        return _multiplexer.GetServer(endpoint);
    }

    [Fact]
    public async Task Challenge_expires_at_ttl_boundary_when_shrunk_to_short_window()
    {
        var store = CreateStore();
        var token = store.CreateChallenge(Guid.NewGuid(), "totp");
        var key = RedisTotpChallengeStore.Key(token);

        var initialTtl = Db.KeyTimeToLive(key);
        initialTtl.Should().NotBeNull();
        initialTtl!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        initialTtl.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));

        Db.KeyExpire(key, TimeSpan.FromMilliseconds(500)).Should().BeTrue();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (Db.KeyExists(key) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        Db.KeyExists(key).Should().BeFalse("entry must vanish after its TTL elapses");
        store.Resolve(token).Should().BeNull("Resolve must surface expired entries identically to missing entries");
    }

    [Fact]
    public async Task Concurrent_writes_to_same_token_converge_to_one_payload()
    {
        var token = $"concurrent-{Guid.NewGuid():N}";
        var key = RedisTotpChallengeStore.Key(token);
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var entryA = JsonSerializer.Serialize(new TotpChallengeEntry(userA, "totp", 0));
        var entryB = JsonSerializer.Serialize(new TotpChallengeEntry(userB, "backup_code", 0));

        var writeA = Db.StringSetAsync(key, entryA, TimeSpan.FromMinutes(5));
        var writeB = Db.StringSetAsync(key, entryB, TimeSpan.FromMinutes(5));
        var results = await Task.WhenAll(writeA, writeB);

        results[0].Should().BeTrue("write A should report success even when racing with write B");
        results[1].Should().BeTrue("write B should report success even when racing with write A");

        var stored = Db.StringGet(key);
        stored.HasValue.Should().BeTrue();
        var parsed = JsonSerializer.Deserialize<TotpChallengeEntry>((string)stored!);
        parsed.Should().NotBeNull();
        new[] { userA, userB }.Should().Contain(parsed!.UserId,
            "value must be one of the two written payloads, never a tear");

        var finalTtl = Db.KeyTimeToLive(key);
        finalTtl.Should().NotBeNull();
        finalTtl!.Value.Should().BeGreaterThan(TimeSpan.FromMinutes(4));

        Db.KeyDelete(key);
    }

    [Fact]
    public void Rate_limit_lockout_is_visible_to_other_replica()
    {
        var replicaA = CreateStore();
        var replicaB = CreateStore();

        var token = replicaA.CreateChallenge(Guid.NewGuid(), "totp");

        for (var i = 0; i < 4; i++)
        {
            var r = replicaA.Resolve(token);
            r.Should().NotBeNull();
            r!.RateLimitExceeded.Should().BeFalse($"replica-A attempt #{i + 1} should still be inside budget");
        }

        var fifth = replicaB.Resolve(token);
        fifth.Should().NotBeNull();
        fifth!.RateLimitExceeded.Should().BeFalse("the 5th attempt across both replicas must remain inside budget");

        var sixth = replicaB.Resolve(token);
        sixth.Should().NotBeNull();
        sixth!.RateLimitExceeded.Should().BeTrue(
            "rate-limit lockout must propagate across replicas — the attempts counter is shared via Redis");

        replicaA.Resolve(token).Should().BeNull("post-lockout, both replicas must observe the entry as removed");
    }

    [Fact]
    public void Store_only_touches_keys_under_totp_challenge_prefix()
    {
        var server = GetServer();
        var keysBefore = server.Keys(pattern: "*").Select(k => (string)k!).ToHashSet(StringComparer.Ordinal);

        var store = CreateStore();
        var token = store.CreateChallenge(Guid.NewGuid(), "totp");
        store.Resolve(token);
        store.Invalidate(token);

        var liveToken = store.CreateChallenge(Guid.NewGuid(), "totp");

        try
        {
            var keysAfter = server.Keys(pattern: "*").Select(k => (string)k!).ToHashSet(StringComparer.Ordinal);
            var introduced = keysAfter.Except(keysBefore).ToList();

            introduced.Should().NotBeEmpty("the live challenge must produce at least one new key");
            introduced.Should().NotBeEmpty().And.OnlyContain(
                k => k.StartsWith("totp:challenge:", StringComparison.Ordinal),
                "RedisTotpChallengeStore must not write keys outside the totp:challenge: namespace");

            introduced.Should().Contain($"{RedisTotpChallengeStore.KeyPrefix}{liveToken}");
        }
        finally
        {
            store.Invalidate(liveToken);
        }
    }
}

