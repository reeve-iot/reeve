using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DiscoveryHostIsolationTests(ReeveApiFactory factory)
{
    [Fact]
    public void Test_host_registers_no_LAN_scanning_discovery_provider()
    {
        var providers = factory.Services.GetServices<IDiscoveryProvider>().ToList();

        providers.Should().NotBeEmpty(
            "removing the LAN scanner must not silently remove the whole discovery pipeline — the " +
            "session-plane provider is still expected to be registered");

        providers.Should().NotContain(
            p => p is MdnsDiscoveryProvider,
            "the shared test host must not browse the real LAN: DiscoveryService persists whatever a scan " +
            "returns into the shared test database asynchronously, outside any test's ResetDatabaseAsync(), " +
            "so real household devices appear as candidate rows no test created");
    }
}
