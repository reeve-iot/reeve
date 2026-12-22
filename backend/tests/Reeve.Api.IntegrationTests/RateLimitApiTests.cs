using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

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
    public async Task A_user_past_the_budget_gets_429_with_the_seconds_to_wait()
    {
        var client = factory.CreateClient();
        TestAuthHandler.UserId = await CreateMemberAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => CreateTokenAsync(client, $"token-{i}")));

        responses.Count(response => response.StatusCode == HttpStatusCode.Created).Should().Be(5);
        var refused = responses.Where(response => response.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        refused.Should().HaveCount(3);
        refused.Should().AllSatisfy(response =>
            int.Parse(response.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture).Should().BeInRange(1, 3600));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task Each_user_has_a_budget_of_their_own()
    {
        var client = factory.CreateClient();
        var alice = await CreateMemberAsync();
        var bob = await CreateMemberAsync();
        TestAuthHandler.UserId = alice;
        await SpendTokenBudgetAsync(client);

        TestAuthHandler.UserId = bob;
        using var response = await CreateTokenAsync(client, "bob");

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Policies_with_the_same_partition_key_do_not_share_a_budget()
    {
        var client = factory.CreateClient();
        TestAuthHandler.UserId = await CreateMemberAsync();
        await SpendTokenBudgetAsync(client);

        using var response = await client.PostAsJsonAsync(
            "/api/users/me/password", new ChangePasswordRequest("Wrong!Horse9", "Correct!Horse9", "Correct!Horse9"));

        response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Anonymous_requests_are_counted_by_client_address()
    {
        using var limited = factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Auth:PermitLimit", "2"));
        var client = limited.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest($"nobody-{i}", "Wrong!Horse9"));
            statuses.Add(response.StatusCode);
        }

        statuses.Take(2).Should().NotContain(HttpStatusCode.TooManyRequests);
        statuses[2].Should().Be(HttpStatusCode.TooManyRequests);
    }

    private Task<Guid> CreateMemberAsync() =>
        factory.CreateUserAsync($"limited-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

    private static Task<HttpResponseMessage> CreateTokenAsync(HttpClient client, string name) =>
        client.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest(name, null));

    private static async Task SpendTokenBudgetAsync(HttpClient client)
    {
        for (var i = 0; i < 5; i++)
        {
            using var created = await CreateTokenAsync(client, $"spent-{i}");
            created.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using var refused = await CreateTokenAsync(client, "refused");
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }
}
