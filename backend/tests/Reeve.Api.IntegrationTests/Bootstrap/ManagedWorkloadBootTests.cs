using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class ManagedWorkloadBootTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_replica_that_declares_both_workload_sections_boots_and_writes_them_to_the_ordinary_rows()
    {
        await factory.ResetDatabaseAsync();
        try
        {
            await using (var replica = factory.WithWebHostBuilder(Declaring))
            {
                using var client = replica.CreateClient();
                await replica.Services.WaitUntilServingAsync();

                (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
                await Spin.UntilAsync(
                    async () => await StoredAsync(replica.Services) is { Provider: { } provider, ConfiguredProviders: { Count: 2 } }
                        && provider == KubernetesProvider.Id,
                    TimeSpan.FromMinutes(2),
                    "the declared settings never reached the rows");
            }
        }
        finally
        {
            await factory.ResetDatabaseAsync();
        }
    }

    private static async Task<WorkloadOrchestratorSettings?> StoredAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkloadSettingsStore>().LoadAsync();
    }

    private static void Declaring(IWebHostBuilder builder)
    {
        builder.UseSetting("Workflow:Engine:ReplicaId", $"managed-workload-boot-{Guid.NewGuid():N}");
        builder.UseSetting("Managed:WorkloadProviders:Kubernetes:Namespace", "reeve-workloads");
        builder.UseSetting("Managed:WorkloadProviders:Kubernetes:ConnectionMode", "inCluster");
        builder.UseSetting("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "");
        builder.UseSetting("Managed:WorkloadOrchestrator:Provider", "kubernetes");
    }
}
