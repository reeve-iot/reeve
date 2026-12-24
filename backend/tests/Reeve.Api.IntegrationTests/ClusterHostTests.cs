using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ClusterHostTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_single_host_serves_and_answers_writes()
    {
        await factory.ResetDatabaseAsync();
        var defaultUserId = TestAuthHandler.UserId;
        try
        {
            using var client = factory.CreateClient();
            (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);

            var adminUserId = await factory.CreateUserAsync("cluster-admin", SeedIds.AdministratorRoleId);
            var memberUserId = await factory.CreateUserAsync("cluster-member", SeedIds.HouseholdMemberRoleId);
            TestAuthHandler.UserId = memberUserId;
            var write = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
                52.2297, 21.0122, null, null, null, null, factory.Clock.UtcNow.AddHours(-1), DeviceKind.Phone, null));
            write.EnsureSuccessStatusCode();

            TestAuthHandler.UserId = adminUserId;
            var history = await client.GetFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>(
                $"/api/locations/user/{memberUserId}/history?limit=100");
            history.Should().ContainSingle();
        }
        finally
        {
            TestAuthHandler.UserId = defaultUserId;
            factory.Clock.Reset();
        }
    }
}
