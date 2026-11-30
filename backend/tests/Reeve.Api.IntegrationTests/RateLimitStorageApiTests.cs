using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class RateLimitStorageApiTests
{
    private readonly ReeveApiFactory factory;

    public RateLimitStorageApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task A_host_with_storage_Redis_still_starts_and_counts()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Storage", "Redis"));
        var client = host.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync($"redis-key-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        (await CreateTokensAsync(client, "redis-key", 6)).Should().Equal(Expected5ThenThrottled);
    }

    [Fact]
    public async Task Two_hosts_on_one_key_prefix_share_one_budget()
    {
        var prefix = $"shared-{Guid.NewGuid():N}";
        using var hostA = factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:KeyPrefix", prefix));
        using var hostB = factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:KeyPrefix", prefix));
        var clientA = hostA.CreateClient();
        var clientB = hostB.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync($"shared-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var onA = await CreateTokensAsync(clientA, "on-a", 5);
        var onB = await CreateTokensAsync(clientB, "on-b", 1);

        onA.Should().AllBeEquivalentTo(HttpStatusCode.Created);
        onB.Should().Equal(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Pat_create_enforces_the_limit_across_concurrent_requests()
    {
        var client = factory.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"redis-rl-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var tasks = Enumerable.Range(0, 8)
            .Select(i => client.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest($"redis-concurrent-{i}", null)))
            .ToArray();

        var responses = await Task.WhenAll(tasks);

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(5);
        responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).Should().Be(3);

        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task Pat_create_partitions_by_user()
    {
        var client = factory.CreateClient();
        var aliceId = await factory.CreateUserAsync(
            $"alice-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var bobId = await factory.CreateUserAsync(
            $"bob-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = aliceId;
        (await CreateTokensAsync(client, "alice", 6)).Should().Equal(Expected5ThenThrottled);

        TestAuthHandler.UserId = bobId;
        (await CreateTokensAsync(client, "bob", 1)).Should().Equal(HttpStatusCode.Created);
    }

    private static readonly HttpStatusCode[] Expected5ThenThrottled =
    [
        HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.Created,
        HttpStatusCode.Created, HttpStatusCode.TooManyRequests,
    ];

    private static async Task<List<HttpStatusCode>> CreateTokensAsync(HttpClient client, string name, int count)
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 1; i <= count; i++)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest($"{name}-{i}", null));
            statuses.Add(response.StatusCode);
        }

        return statuses;
    }
}
