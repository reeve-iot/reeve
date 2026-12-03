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
    private const string EchoId = "pool-fixture.echo";

    private readonly PooledPartsRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public void A_pooled_owner_s_block_registration_is_not_constructed_in_the_backend_at_boot()
    {
        using var mark = Marked(RegistrationMark);
        var root = rig.StageInstallRoot("PluginForPool", "PluginForPool.dll", PooledPartsRig.FixtureTypeId);
        var ledger = new NativeBootLedger();
        var loader = rig.Loader(PooledPartsRig.FixtureTypeId);

        var (_, _, registrations, _, _, _) = loader.Load([root], ledger);

        registrations.Should().BeEmpty();
        ledger.Occurrences.Should().BeEmpty("a construction would have declined the whole plugin");
        var owner = loader.PooledBlockOwners.Should().ContainSingle().Subject;
        owner.PluginTypeId.Should().Be(PooledPartsRig.FixtureTypeId);
        owner.Version.Should().BeNull("the loader passes the database pin, and this install has none");
        owner.AssemblyPath.Should().Be(Path.GetFullPath(Path.Combine(InstallDirectoryOf(root), "PluginForPool.dll")));
        owner.RequestedFallback.Hosts.Should().Equal("example.org");
    }

    [Fact]
    public void A_pooled_owner_carries_the_database_pin_of_its_type_not_the_manifest_s_version()
    {
        var root = rig.StageInstallRoot("PluginForPool", "PluginForPool.dll", PooledPartsRig.FixtureTypeId);
        var loader = rig.Loader(PooledPartsRig.FixtureTypeId);

        loader.Load([root], new NativeBootLedger(), new Dictionary<string, string> { [PooledPartsRig.FixtureTypeId] = PooledPartsRig.Version });

        loader.PooledBlockOwners.Should().ContainSingle().Which.Version.Should().Be(PooledPartsRig.Version);
    }

    [Fact]
    public void A_pooled_owner_s_block_registration_is_not_constructed_in_the_backend_at_a_hot_install()
    {
        using var mark = Marked(RegistrationMark);
        var directory = rig.StageInstall("PluginForPool", "PluginForPool.dll", JsonTypeId);

        var load = rig.Loader(JsonTypeId).LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        load.DeclineReason.Should().BeNull();
        load.Factory.Should().NotBeNull();
        load.Blocks.Should().BeEmpty();
        load.PooledBlocks.Should().NotBeNull();
        load.PooledBlocks!.AssemblyPath.Should().Be(Path.GetFullPath(Path.Combine(directory, "PluginForPool.dll")));
        load.PooledBlocks.PluginTypeId.Should().Be(JsonTypeId);
        load.PooledBlocks.RequestedFallback.Hosts.Should().Equal("example.org");
        load.BootOnlyParts.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeFalse();
    }

    [Fact]
    public void A_pooled_owner_s_block_registration_is_not_constructed_in_the_backend_by_the_install_gate()
    {
        using var mark = Marked(RegistrationMark);
        var directory = rig.StageInstall("PluginForPool", "PluginForPool.dll", JsonTypeId);
        var dll = Path.Combine(directory, "PluginForPool.dll");

        var pooled = rig.Loader(JsonTypeId).InspectNativeRegistration(dll, JsonTypeId);
        var inProcess = rig.Loader().InspectNativeRegistration(dll, JsonTypeId);

        pooled.Inspected.Should().BeTrue();
        pooled.DeclinedReason.Should().BeNull();
        inProcess.DeclinedReason.Should().Contain("PoolBlockFlakyRegistration", "the same mark declines an owner that runs in the backend");
    }

    [Fact]
    public void An_owner_that_does_not_run_in_a_pool_registers_its_blocks_as_before()
    {
        var root = rig.StageInstallRoot("PluginForPool", "PluginForPool.dll", PooledPartsRig.FixtureTypeId);
        var ledger = new NativeBootLedger();
        var loader = rig.Loader();

        var (_, _, registrations, _, _, _) = loader.Load([root], ledger);

        registrations.SelectMany(registration => registration.GetWorkflowBlockFactories())
            .Should().Contain(block => block.BlockTypeId == EchoId);
        loader.PooledBlockOwners.Should().BeEmpty();
        ledger.BootOnlyPartsOf(PooledPartsRig.FixtureTypeId)!.Loaded.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeTrue();
    }

    [Fact]
    public void No_boot_only_block_kind_is_recorded_for_a_pooled_owner_at_boot()
    {
        var root = rig.StageInstallRoot("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var ledger = new NativeBootLedger();

        rig.Loader("lazy-dependency").Load([root], ledger);

        var loaded = ledger.BootOnlyPartsOf("lazy-dependency")!.Loaded;
        loaded.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeFalse();
        loaded.HasFlag(BootOnlyPartKinds.AlertSubscribers).Should().BeTrue("only the block kind is the pool's");
    }

    [Fact]
    public void A_block_only_pooled_type_is_instanceless_at_boot()
    {
        var root = rig.StageInstallRoot("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-only");
        var loader = rig.Loader("blocks-only");

        var (factories, _, registrations, _, _, instanceless) = loader.Load([root], new NativeBootLedger());

        factories.Should().BeEmpty();
        registrations.Should().BeEmpty();
        instanceless.Should().Contain("blocks-only");
        loader.PooledBlockOwners.Should().ContainSingle().Which.PluginTypeId.Should().Be("blocks-only");
    }

    [Fact]
    public void Each_load_answers_the_owners_of_that_load_only()
    {
        var root = rig.StageInstallRoot("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-only");
        var loader = rig.Loader("blocks-only");
        loader.Load([root], new NativeBootLedger());

        loader.Load([Path.Combine(root, "missing")], new NativeBootLedger());

        loader.PooledBlockOwners.Should().BeEmpty();
    }

    private static string InstallDirectoryOf(string root) => InstalledPluginManifest.ScanInstallRoot(root).Single().DirectoryPath;

    private static Mark Marked(string name)
    {
        Environment.SetEnvironmentVariable(name, "set");
        return new Mark(name);
    }

    private sealed class Mark(string name) : IDisposable
    {
        public void Dispose() => Environment.SetEnvironmentVariable(name, null);
    }
}
