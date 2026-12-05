using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PluginTypeDescriberTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("describer-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void The_descriptor_carries_every_member_of_the_factory()
    {
        var descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-fixture"));

        descriptor.PluginTypeId.Should().Be("pool-fixture");
        var factory = descriptor.Factory!;
        factory.DisplayName.Should().Be("Pool fixture");
        factory.Description.Should().NotBeNullOrWhiteSpace();
        factory.Category.Should().Be(PluginCategory.InputOutput);
        factory.ConfigurationSchema.Select(field => field.Name).Should().Equal("mode", "token");
        var mode = factory.ConfigurationSchema[0];
        mode.Type.Should().Be(PluginConfigFieldType.Select);
        mode.Sensitive.Should().BeFalse();
        mode.Options!.Select(option => option.Value).Should().Equal("ok", "throw", "hang");
        factory.ConfigurationSchema[1].Sensitive.Should().BeTrue();
        factory.DiscoveryMatchers.Should().ContainSingle();
        factory.RequestedPermissions.Should().Equal("devices.read", "http.outbound");
        factory.RequestedDeviceTypes.Should().Equal("Switch");
        factory.RequestedHosts.Should().Equal("example.org");
        factory.SupportsConfigFlow.Should().BeTrue();
    }

    [Fact]
    public void Parts_are_described_in_id_order()
    {
        var parts = new PluginTypeDescriber().Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-fixture")).Parts;

        parts.Blocks.Should().HaveCountGreaterThan(1);
        parts.Triggers.Should().HaveCountGreaterThan(1);
        parts.AlertSubscribers.Should().HaveCountGreaterThan(1);
        parts.Blocks.Select(block => block.BlockTypeId).Should().BeInAscendingOrder(StringComparer.Ordinal);
        parts.Triggers.Select(trigger => trigger.TriggerTypeId).Should().BeInAscendingOrder(StringComparer.Ordinal);
        parts.AlertSubscribers.Select(subscriber => subscriber.TypeName).Should().BeInAscendingOrder(StringComparer.Ordinal);
    }

    [Fact]
    public void A_factory_with_a_start_step_supports_the_config_flow_and_one_without_does_not()
    {
        var path = PoolFixtureAssemblies.PathOf("PluginForPool");

        new PluginTypeDescriber().Describe(new DescribeTypeRequest(path, "pool-fixture")).Factory!.SupportsConfigFlow.Should().BeTrue();
        new PluginTypeDescriber().Describe(new DescribeTypeRequest(path, "pool-fixture-no-flows")).Factory!.SupportsConfigFlow.Should().BeFalse();
    }

    [Fact]
    public void Exported_type_ids_lists_every_factory_of_the_assembly()
    {
        var ids = new PluginTypeDescriber().ExportedTypeIds(PoolFixtureAssemblies.PathOf("PluginForPool"));

        ids.Should().Equal("pool-fixture", "pool-fixture-json", "pool-fixture-bare", "pool-fixture-no-flows", "pool-fixture-repair");
    }

    [Fact]
    public void Exported_type_ids_is_empty_for_an_assembly_without_a_registration()
    {
        new PluginTypeDescriber().ExportedTypeIds(PoolFixtureAssemblies.PathOf("PluginWithBlocksOnly")).Should().BeEmpty();
    }

    [Fact]
    public void Describing_a_plugin_that_uses_a_removed_host_type_is_refused_and_names_the_type()
    {
        var path = PoolFixtureAssemblies.PathOf("PluginWithRemovedHostType", "Reeve.Plugins.RemovedHostTypeFixture");

        var refusal = Assert.Throws<PoolCallException>(() =>
            new PluginTypeDescriber().Describe(new DescribeTypeRequest(path, "removed-host-type")));

        refusal.Code.Should().Be(PluginCallCodes.HostTypeMissing);
        refusal.Message.Should().Contain("Reeve.PluginAbstractions.IRemovedFacade");
        refusal.Message.Should().NotContain(Path.DirectorySeparatorChar.ToString());
    }

    [Fact]
    public void A_plugin_whose_only_use_of_a_removed_host_type_is_a_nested_type_is_not_refused_by_the_check()
    {
        var path = PoolFixtureAssemblies.PathOf("PluginWithRemovedNestedHostType", "Reeve.Plugins.RemovedNestedHostTypeFixture");

        var descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(path, "nested"));

        descriptor.Factory.Should().BeNull();
    }

    [Fact]
    public void A_refused_describe_loads_no_assembly()
    {
        var path = PoolFixtureAssemblies.PathOf("PluginWithRemovedHostType", "Reeve.Plugins.RemovedHostTypeFixture");
        var contexts = 0;
        var describer = new PluginTypeDescriber { ContextUsed = _ => contexts++ };

        Assert.Throws<PoolCallException>(() => describer.Describe(new DescribeTypeRequest(path, "removed-host-type")));

        contexts.Should().Be(0);
        AssemblyLoadContext.All.SelectMany(context => context.Assemblies)
            .Select(assembly => assembly.GetName().Name)
            .Should().NotContain("Reeve.Plugins.RemovedHostTypeFixture");
    }

    [Fact]
    public void Exported_type_ids_of_a_plugin_that_uses_a_removed_host_type_is_refused_and_loads_no_assembly()
    {
        var path = PoolFixtureAssemblies.PathOf("PluginWithRemovedHostType", "Reeve.Plugins.RemovedHostTypeFixture");
        var contexts = 0;
        var describer = new PluginTypeDescriber { ContextUsed = _ => contexts++ };

        var refusal = Assert.Throws<PoolCallException>(() => describer.ExportedTypeIds(path));

        refusal.Code.Should().Be(PluginCallCodes.HostTypeMissing);
        refusal.Message.Should().Contain("Reeve.PluginAbstractions.IRemovedFacade");
        contexts.Should().Be(0);
        AssemblyLoadContext.All.SelectMany(context => context.Assemblies)
            .Select(assembly => assembly.GetName().Name)
            .Should().NotContain("Reeve.Plugins.RemovedHostTypeFixture");
    }

    [Fact]
    public void Exported_type_ids_of_a_missing_file_is_refused_by_its_file_name_and_no_directory()
    {
        var refusal = Assert.Throws<PoolCallException>(() =>
            new PluginTypeDescriber().ExportedTypeIds(Path.Combine(_directory, "missing.dll")));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refusal.Message.Should().Be("The assembly 'missing.dll' cannot be loaded (FileNotFoundException).");
    }

    [Fact]
    public void A_missing_file_is_refused()
    {
        var refusal = Assert.Throws<PoolCallException>(() =>
            new PluginTypeDescriber().Describe(new DescribeTypeRequest(Path.Combine(_directory, "missing.dll"), "pool-fixture")));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
    }

    [Fact]
    public void A_missing_file_is_refused_by_its_file_name_and_no_directory()
    {
        var refusal = Assert.Throws<PoolCallException>(() =>
            new PluginTypeDescriber().Describe(new DescribeTypeRequest(Path.Combine(_directory, "missing.dll"), "pool-fixture")));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refusal.Message.Should().Be("The assembly 'missing.dll' cannot be loaded (FileNotFoundException).");
    }

    [Fact]
    public void A_file_that_is_not_an_assembly_is_refused()
    {
        var path = Path.Combine(_directory, "text.dll");
        File.WriteAllText(path, "not an assembly");

        var refusal = Assert.Throws<PoolCallException>(() =>
            new PluginTypeDescriber().Describe(new DescribeTypeRequest(path, "pool-fixture")));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
    }

    [Fact]
    public void Describing_leaves_no_load_context_alive()
    {
        var context = DescribeAndTrackContext();

        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        context.IsAlive.Should().BeFalse();
    }

    [Fact]
    public void Describing_a_factory_that_serialized_its_own_type_leaves_no_load_context_alive()
    {
        var context = DescribeAndTrackContext("pool-fixture-json");

        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        context.IsAlive.Should().BeFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DescribeAndTrackContext(string pluginTypeId = "pool-fixture")
    {
        WeakReference? tracked = null;
        var describer = new PluginTypeDescriber { ContextUsed = context => tracked = new WeakReference(context) };
        var descriptor = describer.Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), pluginTypeId));
        descriptor.PluginTypeId.Should().Be(pluginTypeId);
        return tracked!;
    }
}
