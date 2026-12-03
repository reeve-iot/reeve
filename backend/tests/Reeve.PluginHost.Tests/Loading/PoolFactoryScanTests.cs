using AwesomeAssertions;
using System.Runtime.Loader;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PoolFactoryScanTests
{
    [Fact]
    public void The_factory_of_the_named_type_is_found_case_insensitively()
    {
        var assembly = Load("PluginForPool");

        var factory = PoolFactoryScan.Find(assembly, "POOL-FIXTURE");

        factory.PluginTypeId.Should().Be("pool-fixture");
        AssemblyLoadContext.GetLoadContext(factory.GetType().Assembly).Should().BeSameAs(AssemblyLoadContext.GetLoadContext(assembly))
            .And.BeOfType<PoolPluginLoadContext>();
    }

    [Fact]
    public void A_type_the_assembly_does_not_export_is_refused()
    {
        var assembly = Load("PluginForPool");

        var refusal = Assert.Throws<PoolCallException>(() => PoolFactoryScan.Find(assembly, "other"));

        refusal.Code.Should().Be(PluginCallCodes.TypeNotFound);
        refusal.Message.Should().Contain("pool-fixture");
    }

    [Fact]
    public void An_assembly_without_a_registration_is_refused()
    {
        var assembly = Load("PluginWithBareFactory");

        var refusal = Assert.Throws<PoolCallException>(() => PoolFactoryScan.Find(assembly, "bare-factory"));

        refusal.Code.Should().Be(PluginCallCodes.TypeNotFound);
    }

    [Fact]
    public void A_factory_whose_type_id_throws_is_refused_as_factory_failed()
    {
        var assembly = Load("PluginWithThrowingFactory");

        var refusal = Assert.Throws<PoolCallException>(() => PoolFactoryScan.Find(assembly, "anything"));

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
    }

    [Fact]
    public void A_registration_whose_factories_throw_when_enumerated_is_refused_as_factory_failed()
    {
        var assembly = Load("PluginWithLazyFactories");

        var refusal = Assert.Throws<PoolCallException>(() => PoolFactoryScan.Find(assembly, "anything"));

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
        refusal.Message.Should().Contain("enumerating the factories throws");
    }

    private static System.Reflection.Assembly Load(string fixtureName)
    {
        var path = PoolFixtureAssemblies.PathOf(fixtureName);
        return new PoolPluginLoadContext(path, "scan-" + Guid.NewGuid()).LoadFromAssemblyPath(path);
    }
}
