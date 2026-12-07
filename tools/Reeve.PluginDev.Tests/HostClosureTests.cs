using AwesomeAssertions;
using Reeve.PluginDev.Declare;

namespace Reeve.PluginDev.Tests;

public sealed class HostClosureTests
{
    private static readonly HostClosure Host = HostClosure.OfThisProcess();

    [Theory]
    [InlineData("Reeve.PluginAbstractions")]
    [InlineData("ReeveWorkflow.Abstractions")]
    [InlineData("Reeve.Contracts")]
    [InlineData("Reeve.Adapters.Protocol")]
    [InlineData("Microsoft.Extensions.Logging.Abstractions")]
    [InlineData("Geralt")]
    public void The_host_provides_what_pack_strips(string assemblyName) =>
        Host.Provides(assemblyName).Should().BeTrue();

    [Theory]
    [InlineData("System.Text.Json")]
    [InlineData("System.Xml.XDocument")]
    [InlineData("Microsoft.AspNetCore.Http.Abstractions")]
    public void The_host_provides_the_shared_frameworks(string assemblyName) =>
        Host.Provides(assemblyName).Should().BeTrue();

    [Theory]
    [InlineData("Reeve.Infrastructure")]
    [InlineData("Reeve.Application")]
    [InlineData("Reeve.Workloads.Abstractions")]
    [InlineData("Reeve.Pipeline")]
    [InlineData("Reeve.PluginHost.Protocol")]
    [InlineData("Reeve.Egress")]
    [InlineData("reeve-plugindev")]
    [InlineData("Tmds.LibC")]
    public void The_host_does_not_provide_the_tool_s_own_assemblies(string assemblyName) =>
        Host.Provides(assemblyName).Should().BeFalse();

    [Fact]
    public void Names_compare_ignoring_case() =>
        Host.Provides("reeve.pluginabstractions").Should().BeTrue();
}
