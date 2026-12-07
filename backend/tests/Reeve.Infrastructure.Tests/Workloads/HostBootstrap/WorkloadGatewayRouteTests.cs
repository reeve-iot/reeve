using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class WorkloadGatewayRouteTests
{
    private static readonly Guid Id = Guid.Parse("7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33");

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("ws://reeve-backend.reeve.svc.cluster.local", "ws://reeve-backend.reeve.svc.cluster.local/ws/workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    [InlineData("ws://reeve-backend:8080", "ws://reeve-backend:8080/ws/workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    [InlineData("wss://gw.example/", "wss://gw.example/ws/workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    [InlineData("  wss://gw.example//  ", "wss://gw.example/ws/workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    [InlineData("wss://gw.example/ws/workloads", "wss://gw.example/ws/workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    [InlineData("wss://gw.example/WS/Workloads/", "wss://gw.example/WS/Workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    [InlineData("wss://gw.example/base", "wss://gw.example/base/ws/workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    [InlineData("wss://gw.example/ws/workloadsx", "wss://gw.example/ws/workloadsx/ws/workloads/7d3c1c7e-2b0a-4f0e-9a51-0e6d8a1f2c33")]
    public void Composes_what_the_reference_composes(string? baseUrl, string? expected)
        => WorkloadGatewayRoute.Compose(baseUrl, Id).Should().Be(expected);
}
