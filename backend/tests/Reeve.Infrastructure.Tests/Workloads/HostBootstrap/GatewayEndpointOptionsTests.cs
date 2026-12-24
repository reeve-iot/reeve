using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class GatewayEndpointOptionsTests
{
    [Fact]
    public void Binds_the_reference_section()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workloads:GatewayEndpoint:BackendServiceName"] = "reeve",
            ["Workloads:GatewayEndpoint:DefaultNamespace"] = "home",
            ["Workloads:GatewayEndpoint:BackendPort"] = "9090",
            ["Workloads:GatewayEndpoint:BackendPublishedPort"] = "9080",
            ["Workloads:GatewayEndpoint:BackendServicePort"] = "8443",
            ["Workloads:GatewayEndpoint:BackendNamespace"] = "backend-ns",
        }).Build();
        var services = new ServiceCollection();
        services.AddGatewayEndpointOptions(configuration);

        var bound = services.BuildServiceProvider().GetRequiredService<IOptions<GatewayEndpointOptions>>().Value;

        bound.Should().BeEquivalentTo(new
        {
            BackendServiceName = "reeve",
            DefaultNamespace = "home",
            BackendPort = 9090,
            BackendPublishedPort = 9080,
            BackendServicePort = 8443,
            BackendNamespace = "backend-ns",
        });
    }
}
