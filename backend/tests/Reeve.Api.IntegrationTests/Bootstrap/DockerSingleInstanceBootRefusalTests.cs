using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Xunit;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class DockerSingleInstanceBootRefusalTests(ReeveApiFactory factory)
{
    [Fact]
    public void A_clustered_host_whose_stored_provider_is_docker_fails_its_boot_and_says_why()
    {
        var settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings { Provider = DockerProvider.Id },
            EffectiveProvider = DockerProvider.Id,
            AutoDetected = false,
            Providers = [],
        });
        using var clustered = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Coordination:Clustered", "true");
            builder.UseSetting("Workflow:Engine:ReplicaId", $"docker-refusal-{Guid.NewGuid():N}");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IWorkloadOrchestratorSettingsService>();
                services.AddScoped(_ => settings);
            });
        });

        var start = () => clustered.CreateClient();

        start.Should().Throw<Exception>().Where(e => e.ToString().Contains("single backend instance"));
    }
}
