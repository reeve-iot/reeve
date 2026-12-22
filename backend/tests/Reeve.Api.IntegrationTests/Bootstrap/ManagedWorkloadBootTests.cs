using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class ManagedWorkloadBootTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_replica_that_declares_both_workload_sections_boots_and_its_writer_puts_them_into_the_ordinary_rows()
    {
        await factory.ResetDatabaseAsync();
        try
        {
            await using (var replica = factory.WithWebHostBuilder(Declaring))
            {
                using var client = replica.CreateClient();
                await replica.Services.WaitUntilServingAsync();

                (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
                await replica.Services.GetRequiredService<DeclaredWorkloadSettingsWriter>().ApplyAsync(CancellationToken.None);

                var stored = await StoredAsync(replica.Services);
                stored!.Provider.Should().Be(KubernetesProvider.Id);
                stored.ConfiguredProviders.Should().BeEquivalentTo([KubernetesProvider.Id, ManualProvider.Id]);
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
