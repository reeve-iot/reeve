using Reeve.PluginPackaging.Loading;
using AwesomeAssertions;
using System.Runtime.Loader;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Types;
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
            .And.BeOfType<PluginLoadContext>();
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

    [Fact]
    public async Task A_failed_registration_reads_the_same_for_blocks_triggers_and_types()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, pluginTypeId: "lazy-factories", assemblyPath: PoolFixtureAssemblies.PathOf("PluginWithLazyFactories"));

        var block = await rig.FailureAsync(binding, BlockRig.Request("anything"));
        var trigger = await rig.ArmFailureAsync(binding, TriggerRig.Arm("anything"));
        var type = await Assert.ThrowsAsync<PoolCallException>(() => rig.FactoryAsync(binding));

        block.Code.Should().Be(PluginCallCodes.FactoryFailed);
        block.Message.Should().Be("The registration PluginWithLazyFactories.FaultingBlockRegistration failed: Fixture: listing the blocks throws.");
        trigger.Code.Should().Be(PluginCallCodes.FactoryFailed);
        trigger.Message.Should().Be("The registration PluginWithLazyFactories.FaultingTriggerRegistration failed: Fixture: listing the triggers throws.");
        type.Code.Should().Be(PluginCallCodes.FactoryFailed);
        type.Message.Should().Be("The registration PluginWithLazyFactories.LazyFactoriesRegistration failed: Fixture: enumerating the factories throws.");
    }

    [Fact]
    public void A_cause_longer_than_the_SDK_limit_reaches_the_wire_message_whole()
    {
        var cause = new string('x', 5000);
        var assembly = new UnloadableTypesAssembly("none", [new InvalidOperationException(cause)]);

        var refusal = Assert.Throws<PoolCallException>(() => PoolFactoryScan.TypesAssignableTo(assembly, typeof(object)));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refusal.Message.Should().Be($"The assembly none has types that cannot be loaded: {cause}");
    }

    [Fact]
    public void A_missing_file_cause_reaches_the_wire_message_by_its_simple_file_name()
    {
        var assembly = new UnloadableTypesAssembly("none", [new FileNotFoundException("Could not load file", "/plugins/Missing.Dependency.dll")]);

        var refusal = Assert.Throws<PoolCallException>(() => PoolFactoryScan.TypesAssignableTo(assembly, typeof(object)));

        refusal.Message.Should().Be("The assembly none has types that cannot be loaded: FileNotFoundException: Missing.Dependency.dll");
    }

    private sealed class UnloadableTypesAssembly(string name, Exception[] loaderExceptions) : System.Reflection.Assembly
    {
        public override System.Reflection.AssemblyName GetName() => new(name);

        public override Type[] GetTypes() =>
            throw new System.Reflection.ReflectionTypeLoadException([], loaderExceptions);
    }

    private static System.Reflection.Assembly Load(string fixtureName)
    {
        var path = PoolFixtureAssemblies.PathOf(fixtureName);
        return new PluginLoadContext(path, "scan-" + Guid.NewGuid()).LoadFromAssemblyPath(path);
    }
}
