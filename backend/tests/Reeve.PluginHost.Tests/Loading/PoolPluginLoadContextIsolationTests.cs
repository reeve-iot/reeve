using AwesomeAssertions;
using Reeve.PluginHost.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PoolPluginLoadContextIsolationTests
{
    [Fact]
    public void Two_pool_contexts_resolve_different_versions_of_one_dependency()
    {
        var plugin1Path = PoolFixtureAssemblies.PathOf("PluginWithJson12");
        var plugin2Path = PoolFixtureAssemblies.PathOf("PluginWithJson13");

        var ctx1 = new PoolPluginLoadContext(plugin1Path, "plugin-v1");
        var ctx2 = new PoolPluginLoadContext(plugin2Path, "plugin-v2");

        var asm1 = ctx1.LoadFromAssemblyName(new System.Reflection.AssemblyName("Newtonsoft.Json"));
        var asm2 = ctx2.LoadFromAssemblyName(new System.Reflection.AssemblyName("Newtonsoft.Json"));

        asm1.Should().NotBeSameAs(asm2, "each ALC must produce a distinct Assembly instance for its own dependency");

        asm1.GetName().Version.Should().NotBeNull();
        asm2.GetName().Version.Should().NotBeNull();

        asm1.GetName().Version!.Major.Should().Be(12);
        asm2.GetName().Version!.Major.Should().Be(13);

        ctx1.Retire();
        ctx2.Retire();
    }
}
