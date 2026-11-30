using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class ChallengeStoreConcurrencyTests : IAsyncLifetime
{
    private const int Replicas = 4;
    private const int Rounds = 25;
    private const int MaxAttempts = TotpChallengeStoreConstants.MaxAttempts;

    private readonly RedisContainerFixture _redisFixture;
    private readonly List<IConnectionMultiplexer> _connections = [];

    public ChallengeStoreConcurrencyTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        for (var i = 0; i < Replicas; i++)
        {
            _connections.Add(await _redisFixture.ConnectAsync());
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            connection.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public void N_parallel_wrong_guesses_spend_exactly_N_attempts_and_the_guess_past_the_limit_is_refused()
    {
        var stores = TotpStores();
        for (var round = 0; round < Rounds; round++)
        {
            var token = stores[0].CreateChallenge(Guid.NewGuid(), "totp", "binding");

            var burst = RunAtOnce(MaxAttempts, i => stores[i % Replicas].Resolve(token));

            burst.Should().NotBeEmpty().And.OnlyContain(r => r != null && !r.RateLimitExceeded,
                "each of the {0} simultaneous guesses is within the limit", MaxAttempts);
            stores[round % Replicas].Resolve(token)!.RateLimitExceeded.Should().BeTrue(
                "the burst spent all {0} attempts, so the next one is past the limit (round {1})", MaxAttempts, round);
            stores[0].Resolve(token).Should().BeNull("the refused attempt removed the challenge");
        }
    }

    [Fact]
    public void A_burst_larger_than_the_limit_admits_exactly_the_limit()
    {
        var stores = TotpStores();
        for (var round = 0; round < Rounds; round++)
        {
            var token = stores[0].CreateChallenge(Guid.NewGuid(), "totp", "binding");

            var burst = RunAtOnce(8 * MaxAttempts, i => stores[i % Replicas].Resolve(token));

            burst.Count(r => r is { RateLimitExceeded: false }).Should().Be(MaxAttempts, "round {0}", round);
        }
    }

    [Fact]
    public void Of_concurrent_consumes_of_one_totp_challenge_exactly_one_wins()
    {
        var stores = TotpStores();
        for (var round = 0; round < Rounds; round++)
        {
            var token = stores[0].CreateChallenge(Guid.NewGuid(), "totp", "binding");

            var won = RunAtOnce(16, i => stores[i % Replicas].Invalidate(token));

            won.Count(w => w).Should().Be(1, "only one verify may turn a challenge into a session (round {0})", round);
        }
    }

    [Fact]
    public void Of_concurrent_consumes_of_one_webauthn_assertion_challenge_exactly_one_gets_it()
    {
        var stores = _connections.Select(c => new RedisWebAuthnChallengeStore(
            c,
            Options.Create(new WebAuthnOptions { RpId = "localhost", ChallengeTtlSeconds = 300 }),
            NullLogger<RedisWebAuthnChallengeStore>.Instance)).ToArray();
        for (var round = 0; round < Rounds; round++)
        {
            var parent = $"parent-{Guid.NewGuid():N}";
            stores[0].CreateAssertionChallenge(parent, Guid.NewGuid(), "totp", "{}");

            var taken = RunAtOnce(16, i => stores[i % Replicas].ConsumeAssertionChallenge(parent));

            taken.Count(t => t is not null).Should().Be(1, "an assertion challenge is single-shot (round {0})", round);
        }
    }

    [Fact]
    public void Of_concurrent_consumes_of_one_webauthn_enrollment_challenge_exactly_one_gets_it()
    {
        var stores = _connections.Select(c => new RedisWebAuthnChallengeStore(
            c,
            Options.Create(new WebAuthnOptions { RpId = "localhost", ChallengeTtlSeconds = 300 }),
            NullLogger<RedisWebAuthnChallengeStore>.Instance)).ToArray();
        for (var round = 0; round < Rounds; round++)
        {
            var token = stores[0].CreateEnrollmentChallenge(Guid.NewGuid(), "key", "{}");

            var taken = RunAtOnce(16, i => stores[i % Replicas].ConsumeEnrollmentChallenge(token));

            taken.Count(t => t is not null).Should().Be(1, "an enrolment challenge is single-shot (round {0})", round);
        }
    }

    private RedisTotpChallengeStore[] TotpStores() =>
        _connections.Select(c => new RedisTotpChallengeStore(c, NullLogger<RedisTotpChallengeStore>.Instance)).ToArray();

    private static T[] RunAtOnce<T>(int count, Func<int, T> call)
    {
        var results = new T[count];
        var failures = new Exception?[count];
        using var barrier = new Barrier(count);
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            try
            {
                barrier.SignalAndWait();
                results[i] = call(i);
            }
            catch (Exception ex)
            {
                failures[i] = ex;
            }
        })).ToArray();

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        failures.Should().NotBeEmpty().And.OnlyContain(f => f == null);
        return results;
    }
}
