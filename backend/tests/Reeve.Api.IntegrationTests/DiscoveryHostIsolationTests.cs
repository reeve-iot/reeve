using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.Infrastructure.Maintenance;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DiscoveryHostIsolationTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task The_scan_of_the_test_host_runs_and_does_not_browse_the_real_LAN()
    {
        factory.Services.GetServices<IDiscoveryProvider>().Should().NotContain(
            provider => provider is MdnsDiscoveryProvider,
            "the devices of a real household would appear as candidate rows that no test created");
        var definition = factory.Services.GetServices<MaintenanceStepDefinition>().Single(step => step.Name == DiscoveryScanStep.Name);
        await using var scope = factory.Services.CreateAsyncScope();

        var outcome = await ((IMaintenanceStep)scope.ServiceProvider.GetRequiredService(definition.Step)).RunAsync(CancellationToken.None);

        outcome.Should().BeOfType<StepOutcome.Done>();
    }
}
