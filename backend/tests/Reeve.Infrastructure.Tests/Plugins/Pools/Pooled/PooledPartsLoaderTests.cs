using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

[Collection(PoolBlockMarksCollection.Name)]
public sealed class PooledPartsLoaderTests : IDisposable
{
    private const string RegistrationMark = "POOL_BLOCK_REGISTRATION_MARK";
    private const string JsonTypeId = "pool-fixture-json";
    private const string TriggerOnlyId = "trigger-only";

    private readonly PooledPartsRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public void A_hot_install_does_not_construct_the_block_registration_in_the_backend()
    {
        var directory = rig.StageInstall("PluginForPool", "PluginForPool.dll", JsonTypeId);
        using var mark = new EnvironmentMark(RegistrationMark);

        var load = rig.Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        load.DeclineReason.Should().BeNull();
        load.Factory.Should().NotBeNull();
        load.Blocks.Should().BeEmpty();
        load.PooledOwner.Should().NotBeNull();
        load.PooledOwner!.AssemblyPath.Should().Be(Path.GetFullPath(Path.Combine(directory, "PluginForPool.dll")));
        load.PooledOwner.PluginTypeId.Should().Be(JsonTypeId);
        load.PooledOwner.RequestedFallback.Hosts.Should().Equal("example.org");
        load.PooledOwner.Declared.Parts.Blocks.Should().Contain(block => block.BlockTypeId == "pool-fixture.echo");
        load.BootOnlyParts.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeFalse();
    }

    [Fact]
    public void The_install_gate_does_not_construct_the_block_registration_in_the_backend()
    {
        var directory = rig.StageInstall("PluginForPool", "PluginForPool.dll", JsonTypeId);
        var dll = Path.Combine(directory, "PluginForPool.dll");
        using var mark = new EnvironmentMark(RegistrationMark);

        var inspection = rig.Loader().InspectNativeRegistration(dll, JsonTypeId);

        inspection.Inspected.Should().BeTrue();
        inspection.DeclinedReason.Should().BeNull("the registration would have declined the plugin had the gate constructed it");
    }

    [Fact]
    public void A_hot_install_of_a_manifest_without_a_declaration_is_declined_as_missing()
    {
        var directory = rig.StageInstall("PluginForPool", "PluginForPool.dll", JsonTypeId);
        var manifestPath = Path.Combine(directory, InstalledPluginManifest.FileName);
        var undeclared = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        undeclared.Remove("declared");
        File.WriteAllText(manifestPath, undeclared.ToJsonString());

        var load = rig.Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        load.Factory.Should().BeNull();
        load.DeclineReason.Should().Be("declaration_missing");
        load.PooledOwner.Should().BeNull();
    }

    [Fact]
    public void A_hot_install_does_not_wrap_the_subscriber_types_in_the_backend()
    {
        var directory = rig.StageInstall("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");

        var load = rig.Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        load.AlertSubscribers.Should().BeEmpty();
        load.PooledOwner.Should().NotBeNull();
        load.DeclaresPooledParts.Should().BeTrue();
        load.BootOnlyParts.HasFlag(BootOnlyPartKinds.AlertSubscribers).Should().BeFalse();
    }

    [Fact]
    public void A_hot_install_of_a_type_with_triggers_and_no_block_registration_declares_its_parts()
    {
        var directory = rig.StageInstall("PluginWithTrigger", "PluginWithTrigger.dll", TriggerOnlyId);

        var load = rig.Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        load.PooledOwner.Should().NotBeNull();
        load.DeclaresPooledParts.Should().BeTrue();
        load.PooledOwner!.PluginTypeId.Should().Be(TriggerOnlyId);
        load.BootOnlyParts.HasFlag(BootOnlyPartKinds.Triggers).Should().BeFalse();
    }
}
