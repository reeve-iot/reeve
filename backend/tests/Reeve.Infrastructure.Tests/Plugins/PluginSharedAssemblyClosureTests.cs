using System.Reflection;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSharedAssemblyClosureTests
{
    [Fact]
    public void Every_assembly_on_the_plugin_ABI_is_shared_with_the_plugin_load_context()
    {
        var shared = SharedAssemblyNames();

        var sdk = typeof(IPluginHostServices).Assembly;
        var onTheAbi = new[] { sdk.GetName() }
            .Concat(sdk.GetReferencedAssemblies())
            .Select(a => a.Name!)
            .Where(IsFirstParty)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        onTheAbi.Should().NotBeEmpty("the SDK assembly must be discoverable, or this test proves nothing");

        onTheAbi.Should().BeSubsetOf(shared,
            "a plugin loads its own copy of anything not on this list, which splits type identity and makes the host stop recognising the plugin's registrations — add it to PluginLoadContext.SharedAssemblyNames");
    }

    [Fact]
    public void The_block_SDK_assembly_is_shared()
    {
        SharedAssemblyNames().Should().Contain(typeof(ReeveWorkflow.Abstractions.WorkflowBlockContext).Assembly.GetName().Name);
    }

    private static bool IsFirstParty(string name) =>
        name.StartsWith("Reeve.", StringComparison.Ordinal) || name.StartsWith("ReeveWorkflow.", StringComparison.Ordinal);

    private static string[] SharedAssemblyNames()
    {
        var field = typeof(PluginLoadContext)
            .GetField("SharedAssemblyNames", BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("PluginLoadContext must still hold its shared-assembly allowlist under this name");
        return (string[])field!.GetValue(null)!;
    }
}
