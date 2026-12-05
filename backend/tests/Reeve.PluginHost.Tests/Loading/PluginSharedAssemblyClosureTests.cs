using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PluginSharedAssemblyClosureTests
{
    [Fact]
    public void Every_assembly_on_the_plugin_ABI_is_shared_with_the_plugin_load_context()
    {
        var sdk = typeof(IPluginHostServices).Assembly;
        var onTheAbi = new[] { sdk.GetName() }
            .Concat(sdk.GetReferencedAssemblies())
            .Select(a => a.Name!)
            .Where(IsFirstParty)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        onTheAbi.Should().NotBeEmpty("the SDK assembly must be discoverable, or this test proves nothing");

        onTheAbi.Should().BeSubsetOf(PoolPluginLoadContext.SharedAssemblies,
            "a plugin loads its own copy of anything not on this list, which splits type identity and makes the host stop recognising the plugin's registrations");
    }

    [Fact]
    public void The_block_SDK_assembly_is_shared()
    {
        PoolPluginLoadContext.SharedAssemblies.Should().Contain(typeof(ReeveWorkflow.Abstractions.WorkflowBlockContext).Assembly.GetName().Name);
    }

    [Theory]
    [InlineData("Reeve.PluginAbstractions", true)]
    [InlineData("Reeve.Contracts", true)]
    [InlineData("Microsoft.Extensions.Logging.Abstractions", true)]
    [InlineData("Reeve.Infrastructure", false)]
    [InlineData("Reeve.Domain", false)]
    [InlineData("Reeve.Application", false)]
    [InlineData("Reeve.Application.Abstractions", false)]
    public void Only_the_plugin_ABI_assemblies_are_shared(string assemblyName, bool shared)
    {
        PoolPluginLoadContext.IsShared(assemblyName).Should().Be(shared);
    }

    private static bool IsFirstParty(string name) =>
        name.StartsWith("Reeve.", StringComparison.Ordinal) || name.StartsWith("ReeveWorkflow.", StringComparison.Ordinal);
}
