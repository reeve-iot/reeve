using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Hubs;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class FencedReplicaHttpTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_fenced_replica_stays_ready_answers_requests_and_keeps_its_live_connections()
    {
        await factory.ResetDatabaseAsync();
        var defaultUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = await factory.CreateUserAsync($"fenced-reader-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        try
        {
            await using var replica = await FencedReplica.StartServingAsync(factory);
            (await replica.Client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
            var expected = await replica.Client.GetStringAsync("/api/rooms");

            await using var connection = new HubConnectionBuilder()
                .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options => options.UseTestServer(replica.Server))
                .Build();
            await connection.StartAsync();

            await replica.FenceAsync();
            await replica.Services.GetRequiredService<ReplicaEligibility>().WaitForFenceAsync(0, CancellationToken.None).WaitAsync(FencedReplica.Wait);

            (await replica.Client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await replica.Client.GetStringAsync("/api/rooms")).Should().Be(expected);
            connection.State.Should().Be(HubConnectionState.Connected);
        }
        finally
        {
            TestAuthHandler.UserId = defaultUserId;
        }
    }
}
