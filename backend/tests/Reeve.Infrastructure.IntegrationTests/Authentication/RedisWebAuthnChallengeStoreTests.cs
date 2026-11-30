using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class RedisWebAuthnChallengeStoreTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;

    public RedisWebAuthnChallengeStoreTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync() => _multiplexer = await _redisFixture.ConnectAsync();

    public ValueTask DisposeAsync()
    {
        _multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    private RedisWebAuthnChallengeStore CreateStore() =>
        new(_multiplexer,
            Options.Create(new WebAuthnOptions { RpId = "localhost", ChallengeTtlSeconds = 300 }),
            NullLogger<RedisWebAuthnChallengeStore>.Instance);

    [Fact]
    public void Enrollment_challenge_created_on_one_replica_is_consumable_on_a_peer()
    {
        var replicaA = CreateStore();
        var replicaB = CreateStore();
        var userId = Guid.NewGuid();

        var token = replicaA.CreateEnrollmentChallenge(userId, "My Key", "{\"opt\":1}");
        token.Should().NotBeNullOrWhiteSpace();

        var entry = replicaB.ConsumeEnrollmentChallenge(token);

        entry.Should().NotBeNull();
        entry!.UserId.Should().Be(userId);
        entry.FriendlyName.Should().Be("My Key");
        entry.OptionsJson.Should().Be("{\"opt\":1}");
    }

    [Fact]
    public void Assertion_challenge_created_on_one_replica_is_consumable_on_a_peer()
    {
        var replicaA = CreateStore();
        var replicaB = CreateStore();
        var userId = Guid.NewGuid();
        var parentToken = "parent-" + Guid.NewGuid().ToString("N");

        var token = replicaA.CreateAssertionChallenge(parentToken, userId, "password", "{\"assert\":true}");
        token.Should().Be(parentToken);

        var entry = replicaB.ConsumeAssertionChallenge(parentToken);

        entry.Should().NotBeNull();
        entry!.UserId.Should().Be(userId);
        entry.ParentTotpChallengeToken.Should().Be(parentToken);
        entry.PrimaryMethod.Should().Be("password");
        entry.OptionsJson.Should().Be("{\"assert\":true}");
    }

    [Fact]
    public void Consume_is_single_shot_second_consume_returns_null()
    {
        var store = CreateStore();
        var token = store.CreateEnrollmentChallenge(Guid.NewGuid(), "k", "{}");

        store.ConsumeEnrollmentChallenge(token).Should().NotBeNull();
        store.ConsumeEnrollmentChallenge(token).Should().BeNull("the entry is consumed on first lookup");
    }

    [Fact]
    public void Consume_returns_null_for_unknown_token()
    {
        var store = CreateStore();
        store.ConsumeEnrollmentChallenge("nope-" + Guid.NewGuid()).Should().BeNull();
        store.ConsumeAssertionChallenge("nope-" + Guid.NewGuid()).Should().BeNull();
    }
}
