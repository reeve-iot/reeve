using AwesomeAssertions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class HostTypeCheckTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("host-type-check-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_type_the_shared_assembly_no_longer_has_is_named()
    {
        var path = PoolFixtureAssemblies.PathOf("PluginWithRemovedHostType", "Reeve.Plugins.RemovedHostTypeFixture");

        HostTypeCheck.Missing(path).Should().Equal("Reeve.PluginAbstractions.IRemovedFacade (Reeve.PluginAbstractions)");
    }

    [Fact]
    public void A_plugin_that_uses_only_present_types_has_nothing_missing()
    {
        HostTypeCheck.Missing(PoolFixtureAssemblies.PathOf("PluginForPool")).Should().BeEmpty();
    }

    [Fact]
    public void A_file_without_metadata_is_refused_as_not_loadable()
    {
        var path = Path.Combine(_directory, "text.dll");
        File.WriteAllText(path, "not an assembly");

        var refusal = Assert.Throws<PoolCallException>(() => HostTypeCheck.Missing(path));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refusal.Message.Should().Contain("text.dll");
        refusal.Message.Should().NotContain(Path.DirectorySeparatorChar.ToString());
    }
}
