using System.Reflection;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginPackaging.Tests.Loading;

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

        onTheAbi.Should().BeSubsetOf(HostSharedAssemblies.Names,
            "a plugin loads its own copy of anything not on this list, which splits type identity and makes the host stop recognising the plugin's registrations");
    }

    [Fact]
    public void The_block_SDK_assembly_is_shared()
    {
        HostSharedAssemblies.Names.Should().Contain(typeof(ReeveWorkflow.Abstractions.WorkflowBlockContext).Assembly.GetName().Name);
    }

    [Fact]
    public void Every_assembly_the_pool_shares_with_plugins_is_built_at_the_sdks_version()
    {
        var sdk = typeof(IPluginHostServices).Assembly;
        var sdkVersion = sdk.GetName().Version;
        var thisRepository = RepositoryUrl(sdk);

        thisRepository.Should().NotBeNullOrEmpty("the build stamps the repository an assembly comes from, and the filter below depends on it");

        var builtHere = HostSharedAssemblies.Names
            .Select(Assembly.Load)
            .Where(a => RepositoryUrl(a) == thisRepository)
            .Select(a => a.GetName())
            .ToArray();

        builtHere.Select(a => a.Name).Should().Contain("Reeve.Adapters.Protocol");
        builtHere.Should().OnlyContain(
            a => a.Version == sdkVersion,
            "the runtime refuses a shared assembly whose version is below the plugin's reference, so a build that stamps one shared assembly lower than the SDK refuses plugins built against the published packages");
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
        HostSharedAssemblies.IsShared(assemblyName).Should().Be(shared);
    }

    [Fact]
    public void A_plugin_context_hands_a_shared_assembly_to_the_host_instead_of_loading_its_own_copy()
    {
        var context = new PluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "shared-resolution");
        try
        {
            var resolved = context.LoadFromAssemblyName(typeof(IPluginHostServices).Assembly.GetName());

            resolved.Should().BeSameAs(typeof(IPluginHostServices).Assembly);
        }
        finally
        {
            context.Retire();
        }
    }

    private static string? RepositoryUrl(Assembly assembly) =>
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "RepositoryUrl")?.Value;

    private static bool IsFirstParty(string name) =>
        name.StartsWith("Reeve.", StringComparison.Ordinal) || name.StartsWith("ReeveWorkflow.", StringComparison.Ordinal);
}
