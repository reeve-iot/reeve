using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.RateLimiting;

[Collection("RedisIntegration")]
public sealed class RedisLoginAttemptGateTests : IAsyncLifetime
{
    private const int MaxAttempts = 5;
    private static readonly IPAddress Attacker = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress Household = IPAddress.Parse("2001:db8:1:2::20");

    private readonly RedisContainerFixture redisFixture;
    private readonly string keyPrefix = $"test{Guid.NewGuid():N}";
    private IConnectionMultiplexer replicaA = null!;
    private IConnectionMultiplexer replicaB = null!;

    public RedisLoginAttemptGateTests(RedisContainerFixture redisFixture)
    {
        this.redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        replicaA = await redisFixture.ConnectAsync();
        replicaB = await redisFixture.ConnectAsync();
    }

    public ValueTask DisposeAsync()
    {
        replicaA.Dispose();
        replicaB.Dispose();
        return ValueTask.CompletedTask;
    }

    private LoginAttemptGate Gate(IConnectionMultiplexer replica) => new(
        new RedisRateLimitStorage(replica),
        Options.Create(new RateLimitingStorageOptions { KeyPrefix = keyPrefix }),
        Options.Create(new LoginLockoutOptions { MaxAttempts = MaxAttempts, DurationSeconds = 900 }),
        NullLogger<LoginAttemptGate>.Instance);

    [Fact]
    public async Task Failures_counted_on_one_replica_block_the_address_on_another()
    {
        var gateA = Gate(replicaA);
        for (var i = 0; i < MaxAttempts; i++)
        {
            (await gateA.BeginAsync(Attacker)).Blocked.Should().BeFalse();
        }

        var onB = await Gate(replicaB).BeginAsync(Attacker);

        onB.Blocked.Should().BeTrue();
        onB.RetryAfter.Should().BeCloseTo(TimeSpan.FromSeconds(900), TimeSpan.FromSeconds(5));
        (await Gate(replicaB).BeginAsync(Household)).Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_guesses_across_replicas_verify_at_most_MaxAttempts_passwords()
    {
        var gates = new[] { Gate(replicaA), Gate(replicaB) };

        var attempts = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => gates[i % 2].BeginAsync(Attacker)));

        attempts.Count(attempt => !attempt.Blocked).Should().Be(MaxAttempts);
    }

    [Fact]
    public async Task An_attempt_returned_on_another_replica_frees_its_permit()
    {
        var gateA = Gate(replicaA);
        for (var i = 0; i < MaxAttempts - 1; i++)
        {
            await gateA.BeginAsync(Household);
        }

        await Gate(replicaB).ReturnAsync(await gateA.BeginAsync(Household));

        (await Gate(replicaB).BeginAsync(Household)).Blocked.Should().BeFalse();
        (await gateA.BeginAsync(Household)).Blocked.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_returns_across_replicas_each_hand_back_their_permit()
    {
        var gates = new[] { Gate(replicaA), Gate(replicaB) };
        var attempts = new List<LoginAttempt>();
        for (var i = 0; i < MaxAttempts; i++)
        {
            attempts.Add(await gates[i % 2].BeginAsync(Household));
        }

        await Task.WhenAll(attempts.Select((attempt, i) => gates[i % 2].ReturnAsync(attempt)));

        for (var i = 0; i < MaxAttempts; i++)
        {
            (await gates[i % 2].BeginAsync(Household)).Blocked.Should().BeFalse();
        }
    }

    [Fact]
    public async Task A_release_never_creates_a_counter()
    {
        var key = $"{keyPrefix}:release:missing";

        await new RedisRateLimitStorage(replicaA).ReleaseAsync(key);

        (await replicaA.GetDatabase().KeyExistsAsync(key)).Should().BeFalse();
    }

    [Fact]
    public async Task A_release_keeps_the_windows_end()
    {
        var key = $"{keyPrefix}:release:ttl";
        var storage = new RedisRateLimitStorage(replicaA);
        await storage.TryAcquireAsync(key, 5, TimeSpan.FromMinutes(10));
        await storage.TryAcquireAsync(key, 5, TimeSpan.FromMinutes(10));

        await storage.ReleaseAsync(key);
        await storage.ReleaseAsync(key);
        await storage.ReleaseAsync(key);

        var database = replicaA.GetDatabase();
        ((long)await database.StringGetAsync(key)).Should().Be(0);
        (await database.KeyTimeToLiveAsync(key)).Should().BeGreaterThan(TimeSpan.FromMinutes(9));
    }
}
