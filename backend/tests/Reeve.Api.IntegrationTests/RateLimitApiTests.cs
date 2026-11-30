using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using StackExchange.Redis;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class RateLimitApiTests
{
    private readonly ReeveApiFactory factory;

    public RateLimitApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public void IConnectionMultiplexer_is_registered_exactly_once_in_DI()
    {
        using var probeFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:KeyPrefix", $"probe-{Guid.NewGuid():N}");
        });
        _ = probeFactory.CreateClient();

        var allMultiplexers = probeFactory.Services.GetServices<IConnectionMultiplexer>().ToList();
        allMultiplexers.Should().HaveCount(1,
            "the Redis backend must reuse the existing singleton — no second multiplexer may be registered");

        var resolved = probeFactory.Services.GetRequiredService<IConnectionMultiplexer>();
        resolved.Should().BeSameAs(allMultiplexers[0]);
    }

    [Fact]
    public async Task POST_pat_with_redis_storage_returns_429_after_5_requests_for_same_user()
    {
        using var redisFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:KeyPrefix", $"probe-redis-{Guid.NewGuid():N}");
        });
        var client = redisFactory.CreateClient();

        var userId = await factory.CreateUserAsync(
            $"probe-redis-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var statuses = new List<HttpStatusCode>();
        for (var i = 1; i <= 6; i++)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest($"probe-redis-{i}", null));
            statuses.Add(response.StatusCode);
        }

        statuses.Take(5).Should().AllBeEquivalentTo(HttpStatusCode.Created,
            "first 5 PAT creations must succeed under the 5/hour Redis-backed budget");
        statuses[5].Should().Be(HttpStatusCode.TooManyRequests,
            "the 6th PAT creation in the same window must be throttled by the shared Redis counter");
    }

    [Fact]
    public async Task POST_pat_with_redis_storage_does_not_carry_budget_across_different_users()
    {
        using var redisFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:KeyPrefix", $"probe-partition-{Guid.NewGuid():N}");
        });
        var client = redisFactory.CreateClient();

        var aliceId = await factory.CreateUserAsync(
            $"probe-alice-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var bobId = await factory.CreateUserAsync(
            $"probe-bob-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = aliceId;
        for (var i = 1; i <= 5; i++)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest($"alice-{i}", null));
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }
        using (var blocked = await client.PostAsJsonAsync(
            "/api/users/me/tokens",
            new CreatePersonalAccessTokenRequest("alice-6", null)))
        {
            blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        TestAuthHandler.UserId = bobId;
        using var bobResponse = await client.PostAsJsonAsync(
            "/api/users/me/tokens",
            new CreatePersonalAccessTokenRequest("bob-1", null));
        bobResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "the Redis-backed counter must partition by user id, not be shared");
    }

    [Fact]
    public async Task Redis_storage_counter_survives_api_instance_restart()
    {
        var sharedKeyPrefix = $"probe-redis-restart-{Guid.NewGuid():N}";

        var userId = await factory.CreateUserAsync(
            $"restart-user-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        using (var instanceA = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:KeyPrefix", sharedKeyPrefix);
        }))
        {
            var clientA = instanceA.CreateClient();
            await instanceA.Services.WaitUntilServingAsync();
            for (var i = 1; i <= 5; i++)
            {
                using var ok = await clientA.PostAsJsonAsync(
                    "/api/users/me/tokens",
                    new CreatePersonalAccessTokenRequest($"redis-restart-A-{i}", null));
                ok.StatusCode.Should().Be(HttpStatusCode.Created);
            }
            using var aThrottled = await clientA.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest("redis-restart-A-6", null));
            aThrottled.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        using (var instanceB = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:KeyPrefix", sharedKeyPrefix);
        }))
        {
            var clientB = instanceB.CreateClient();
            await instanceB.Services.WaitUntilServingAsync();
            using var stillBlocked = await clientB.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest("redis-restart-B-1", null));
            stillBlocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
                "the Redis-backed counter must persist across an API instance restart");
        }
    }
}
