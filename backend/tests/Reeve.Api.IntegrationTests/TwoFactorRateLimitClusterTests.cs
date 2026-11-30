using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class TwoFactorRateLimitClusterTests
{
    private readonly ReeveApiFactory factory;

    public TwoFactorRateLimitClusterTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task The_2fa_verify_budget_is_shared_by_every_replica()
    {
        var prefix = $"cluster-2fa-{Guid.NewGuid():N}";
        using var replicaA = Replica.Start(factory, prefix);
        using var replicaB = Replica.Start(factory, prefix);
        TestAuthHandler.UserId = await factory.CreateUserAsync($"verify-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var statuses = await AlternateAsync(replicaA, replicaB, 100,
            client => client.PostAsJsonAsync("/api/auth/2fa/verify", new TotpLoginVerifyRequest("no-such-challenge", "123456")));
        using var next = await replicaA.Client.PostAsJsonAsync("/api/auth/2fa/verify", new TotpLoginVerifyRequest("no-such-challenge", "123456"));

        statuses.Should().NotContain(HttpStatusCode.TooManyRequests, "100 verifies per minute are within the budget");
        next.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the two replicas spent one budget between them");
    }

    [Fact]
    public async Task The_anonymous_reset_link_budget_is_shared_by_every_replica()
    {
        var prefix = $"cluster-2fa-{Guid.NewGuid():N}";
        using var replicaA = Replica.Start(factory, prefix);
        using var replicaB = Replica.Start(factory, prefix);
        TestAuthHandler.UserId = await factory.CreateUserAsync($"reset-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var statuses = await AlternateAsync(replicaA, replicaB, 10,
            client => client.PostAsync($"/api/auth/2fa/reset/not-a-token-{Guid.NewGuid():N}", content: null));
        using var next = await replicaB.Client.PostAsync($"/api/auth/2fa/reset/not-a-token-{Guid.NewGuid():N}", content: null);

        statuses.Should().AllBeEquivalentTo(HttpStatusCode.BadRequest, "10 redeems per hour are within the budget");
        next.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the two replicas spent one budget between them");
    }

    private static async Task<List<HttpStatusCode>> AlternateAsync(
        Replica a, Replica b, int count, Func<HttpClient, Task<HttpResponseMessage>> send)
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < count; i++)
        {
            using var response = await send(i % 2 == 0 ? a.Client : b.Client);
            statuses.Add(response.StatusCode);
        }

        return statuses;
    }

    private sealed record Replica(WebApplicationFactory<Program> Host, HttpClient Client) : IDisposable
    {
        public void Dispose()
        {
            Client.Dispose();
            Host.Dispose();
        }

        public static Replica Start(ReeveApiFactory factory, string keyPrefix)
        {
            var host = factory.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("RateLimiting:KeyPrefix", keyPrefix);
            });
            return new Replica(host, host.CreateClient());
        }
    }
}
