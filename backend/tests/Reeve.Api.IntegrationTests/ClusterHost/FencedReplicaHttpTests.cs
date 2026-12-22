using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class FencedReplicaHttpTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_fenced_replica_reads_not_ready_and_answers_the_requests_that_still_reach_it()
    {
        await factory.ResetDatabaseAsync();
        var defaultUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = await factory.CreateUserAsync($"fenced-reader-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        try
        {
            await using var replica = await FencedReplica.StartServingAsync(factory);
            (await replica.Client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
            var expected = await replica.Client.GetStringAsync("/api/rooms");

            await replica.FenceAsync();

            (await replica.Client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await replica.Client.GetStringAsync("/api/rooms")).Should().Be(expected);
        }
        finally
        {
            TestAuthHandler.UserId = defaultUserId;
        }
    }
}
