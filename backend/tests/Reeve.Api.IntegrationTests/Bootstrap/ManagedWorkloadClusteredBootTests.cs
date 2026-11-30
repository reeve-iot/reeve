using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class ManagedWorkloadClusteredBootTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_clustered_replica_that_declares_both_workload_sections_boots_on_version_0_and_serves()
    {
        await factory.ResetDatabaseAsync();
        try
        {
            await using (var replica = factory.WithWebHostBuilder(Declaring))
            {
                using var client = replica.CreateClient();
                await replica.Services.WaitUntilServingAsync();

                (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
            }
        }
        finally
        {
            await factory.ResetDatabaseAsync();
        }
    }

    private static void Declaring(IWebHostBuilder builder)
    {
        builder.UseSetting("Coordination:Clustered", "true");
        builder.UseSetting("Workflow:Engine:ReplicaId", $"managed-workload-boot-{Guid.NewGuid():N}");
        builder.UseSetting("Managed:WorkloadProviders:Kubernetes:Namespace", "reeve-workloads");
        builder.UseSetting("Managed:WorkloadProviders:Kubernetes:ConnectionMode", "inCluster");
        builder.UseSetting("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "");
        builder.UseSetting("Managed:WorkloadOrchestrator:Provider", "kubernetes");
    }
}
