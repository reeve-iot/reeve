using AwesomeAssertions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class RedisTotpResetTokenServiceTests : IAsyncLifetime
{
    private readonly RedisContainerFixture redisFixture;
    private readonly List<IConnectionMultiplexer> multiplexers = [];
    private readonly TestClock clock = new(DateTimeOffset.UtcNow);

    public RedisTotpResetTokenServiceTests(RedisContainerFixture redisFixture)
    {
        this.redisFixture = redisFixture;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (var multiplexer in multiplexers)
        {
            multiplexer.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task<RedisTotpResetTokenService> NewReplicaAsync()
    {
        var multiplexer = await redisFixture.ConnectAsync();
        multiplexers.Add(multiplexer);
        return new RedisTotpResetTokenService(multiplexer, clock);
    }

    [Fact]
    public async Task A_token_issued_on_one_replica_resolves_on_another()
    {
        var targetUserId = Guid.NewGuid();
        var adminId = Guid.NewGuid();

        var token = await (await NewReplicaAsync()).IssueResetTokenAsync(targetUserId, adminId);
        var resolution = await (await NewReplicaAsync()).ResolveAndConsumeAsync(token);

        resolution.TargetUserId.Should().Be(targetUserId);
        resolution.IssuedByAdminId.Should().Be(adminId);
        resolution.ExpiresAt.Should().Be(clock.UtcNow + RedisTotpResetTokenService.TokenTtl);
    }

    [Fact]
    public async Task A_token_can_only_be_used_once_across_replicas()
    {
        var token = await (await NewReplicaAsync()).IssueResetTokenAsync(Guid.NewGuid(), Guid.NewGuid());
        await (await NewReplicaAsync()).ResolveAndConsumeAsync(token);

        var replay = await NewReplicaAsync();
        var act = async () => await replay.ResolveAndConsumeAsync(token);

        await act.Should().ThrowAsync<TotpResetTokenInvalidException>(
            "single use must be enforced in Redis, not in the memory of the replica that redeemed it");
    }

    [Fact]
    public async Task Concurrent_resolutions_of_one_token_yield_exactly_one_winner()
    {
        var replicas = new List<RedisTotpResetTokenService>();
        for (var i = 0; i < 4; i++)
        {
            replicas.Add(await NewReplicaAsync());
        }

        for (var round = 0; round < 20; round++)
        {
            var token = await replicas[0].IssueResetTokenAsync(Guid.NewGuid(), Guid.NewGuid());
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var attempts = Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
            {
                await start.Task;
                try
                {
                    await replicas[i % replicas.Count].ResolveAndConsumeAsync(token);
                    return true;
                }
                catch (TotpResetTokenInvalidException)
                {
                    return false;
                }
            })).ToArray();

            start.SetResult();
            var results = await Task.WhenAll(attempts);

            results.Count(won => won).Should().Be(1,
                $"round {round}: two admins' reset links must not both disable one user's second factor");
        }
    }

    [Fact]
    public async Task A_token_past_its_expiry_is_refused_and_consumed()
    {
        var replica = await NewReplicaAsync();
        var token = await replica.IssueResetTokenAsync(Guid.NewGuid(), Guid.NewGuid());
        clock.UtcNow += RedisTotpResetTokenService.TokenTtl + TimeSpan.FromSeconds(1);

        var expired = async () => await replica.ResolveAndConsumeAsync(token);
        await expired.Should().ThrowAsync<TotpResetTokenInvalidException>();

        clock.UtcNow -= RedisTotpResetTokenService.TokenTtl;
        var retry = async () => await replica.ResolveAndConsumeAsync(token);
        await retry.Should().ThrowAsync<TotpResetTokenInvalidException>(
            "an expired token is taken like any other, so winding the clock back cannot revive it");
    }

    [Fact]
    public async Task An_unreadable_payload_is_refused_and_consumed()
    {
        var replica = await NewReplicaAsync();
        var token = await replica.IssueResetTokenAsync(Guid.NewGuid(), Guid.NewGuid());
        var key = (RedisKey)(RedisTotpResetTokenService.KeyPrefix + token);
        await multiplexers[0].GetDatabase().StringSetAsync(key, "{not json", RedisTotpResetTokenService.TokenTtl);

        var act = async () => await replica.ResolveAndConsumeAsync(token);

        await act.Should().ThrowAsync<TotpResetTokenInvalidException>();
        (await multiplexers[0].GetDatabase().KeyExistsAsync(key)).Should().BeFalse(
            "a corrupt token is taken like any other, so it cannot be retried");
    }
}
