using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class RedisTotpChallengeStoreTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;

    public RedisTotpChallengeStoreTests(RedisContainerFixture redisFixture)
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

    [Fact]
    public void CreateChallenge_returns_token_that_resolves_with_same_user()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();

        var token = store.CreateChallenge(userId, "totp");
        token.Should().NotBeNullOrWhiteSpace();

        var resolution = store.Resolve(token);
        resolution.Should().NotBeNull();
        resolution!.UserId.Should().Be(userId);
        resolution.PrimaryMethod.Should().Be("totp");
        resolution.RateLimitExceeded.Should().BeFalse();
    }

    [Fact]
    public void A_federated_challenge_keeps_its_provider_link_on_every_replica()
    {
        var replicaA = CreateStore();
        var replicaB = CreateStore();
        var link = new FederatedSessionLink(Guid.NewGuid(), "idp-refresh-token", DateTimeOffset.Parse("2026-11-20T12:00:00Z"));
        var token = replicaA.CreateChallenge(Guid.NewGuid(), "oidc", federation: link);

        replicaB.Peek(token)!.Federation.Should().Be(link);
        replicaB.Resolve(token)!.Federation.Should().Be(link);
    }

    [Fact]
    public void Peek_is_repeatable_on_any_replica_and_spends_no_attempt()
    {
        var replicaA = CreateStore();
        var replicaB = CreateStore();
        var userId = Guid.NewGuid();
        var token = replicaA.CreateChallenge(userId, "webauthn");

        for (var i = 0; i < 10; i++)
        {
            var peeked = replicaB.Peek(token);
            peeked.Should().NotBeNull();
            peeked!.UserId.Should().Be(userId);
            peeked.PrimaryMethod.Should().Be("webauthn");
            peeked.RateLimitExceeded.Should().BeFalse();
        }

        for (var i = 0; i < 5; i++)
        {
            replicaA.Resolve(token)!.RateLimitExceeded.Should().BeFalse($"attempt {i + 1} of 5 is still allowed");
        }

        replicaA.Resolve(token)!.RateLimitExceeded.Should().BeTrue("the peeks spent none of the five attempts");
    }

    [Fact]
    public void Peek_returns_null_for_an_unknown_or_invalidated_token()
    {
        var store = CreateStore();
        store.Peek("definitely-not-a-real-token-" + Guid.NewGuid()).Should().BeNull();

        var token = store.CreateChallenge(Guid.NewGuid(), "totp");
        store.Invalidate(token);
        store.Peek(token).Should().BeNull();
    }

    [Fact]
    public void Resolve_returns_null_for_unknown_token()
    {
        var store = CreateStore();
        var resolution = store.Resolve("definitely-not-a-real-token-" + Guid.NewGuid());
        resolution.Should().BeNull();
    }

    [Fact]
    public void Invalidate_removes_token_so_subsequent_resolve_returns_null()
    {
        var store = CreateStore();
        var token = store.CreateChallenge(Guid.NewGuid(), "totp");

        store.Invalidate(token);

        store.Resolve(token).Should().BeNull();
    }

    [Fact]
    public void Resolve_after_max_attempts_flags_rate_limit_exceeded_and_removes_entry()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var token = store.CreateChallenge(userId, "totp");

        for (var i = 0; i < 5; i++)
        {
            var r = store.Resolve(token);
            r.Should().NotBeNull();
            r!.RateLimitExceeded.Should().BeFalse($"attempt #{i + 1} should not trip rate limit");
        }

        var sixth = store.Resolve(token);
        sixth.Should().NotBeNull();
        sixth!.RateLimitExceeded.Should().BeTrue("6th attempt must report rate-limit exceeded");
        sixth.UserId.Should().Be(userId);

        store.Resolve(token).Should().BeNull();
    }

    [Fact]
    public void Key_uses_spec_mandated_prefix()
    {
        RedisTotpChallengeStore.Key("abc").Should().Be("totp:challenge:abc");
    }

    [Fact]
    public void CreateChallenge_sets_five_minute_ttl_on_stored_entry()
    {
        var store = CreateStore();
        var token = store.CreateChallenge(Guid.NewGuid(), "totp");

        var ttl = _multiplexer.GetDatabase().KeyTimeToLive(RedisTotpChallengeStore.Key(token));
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.FromMinutes(4))
            .And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Resolve_preserves_remaining_ttl_when_incrementing_attempts()
    {
        var store = CreateStore();
        var token = store.CreateChallenge(Guid.NewGuid(), "totp");
        var db = _multiplexer.GetDatabase();
        var key = RedisTotpChallengeStore.Key(token);

        db.KeyExpire(key, TimeSpan.FromSeconds(30));
        var ttlBefore = db.KeyTimeToLive(key);
        ttlBefore.Should().NotBeNull();

        store.Resolve(token);

        var ttlAfter = db.KeyTimeToLive(key);
        ttlAfter.Should().NotBeNull();
        ttlAfter!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Two_store_instances_sharing_redis_see_each_other_state()
    {
        var replicaA = CreateStore();
        var replicaB = CreateStore();
        var userId = Guid.NewGuid();

        var token = replicaA.CreateChallenge(userId, "totp");

        var resolution = replicaB.Resolve(token);
        resolution.Should().NotBeNull();
        resolution!.UserId.Should().Be(userId);
        resolution.RateLimitExceeded.Should().BeFalse();
    }
}
