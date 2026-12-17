using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;
using Reeve.PluginHost.Loading;
using Reeve.PluginPackaging.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PluginContextOrleansBoundaryTests
{
    [Theory]
    [InlineData("Orleans.Core")]
    [InlineData("Orleans.Core.Abstractions")]
    [InlineData("Orleans.Serialization")]
    [InlineData("Orleans.Runtime")]
    [InlineData("Reeve.PluginHost.Grains")]
    public void A_plugin_context_never_loads_an_Orleans_assembly_into_itself_once_the_plugin_assembly_is_loaded(string assemblyName)
    {
        var path = PoolFixtureAssemblies.PathOf("PluginForPool");
        var context = new PluginLoadContext(path, "boundary-" + Guid.NewGuid());
        var plugin = context.LoadFromAssemblyPath(path);

        var factory = PoolFactoryScan.Find(plugin, "pool-fixture");
        var resolved = Resolve(context, assemblyName);

        factory.PluginTypeId.Should().Be("pool-fixture");
        resolved.Should().Match<Assembly?>(assembly => assembly == null || AssemblyLoadContext.GetLoadContext(assembly) != context);
        context.Assemblies.Select(assembly => assembly.GetName().Name).Should().NotContain(name => IsOrleansBoundary(name));
    }

    [Fact]
    public void No_assembly_shared_with_a_plugin_context_is_an_Orleans_assembly()
    {
        HostSharedAssemblies.Names.Should().NotContain(name => name.StartsWith("Orleans", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Reeve.PluginHost.Grains", StringComparison.OrdinalIgnoreCase));
    }

    private static Assembly? Resolve(AssemblyLoadContext context, string assemblyName)
    {
        try
        {
            return context.LoadFromAssemblyName(new AssemblyName(assemblyName));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static bool IsOrleansBoundary(string? name) =>
        name is not null && (name.StartsWith("Orleans.", StringComparison.Ordinal) || name == "Reeve.PluginHost.Grains");
}
