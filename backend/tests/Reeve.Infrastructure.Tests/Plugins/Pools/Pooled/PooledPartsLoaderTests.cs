using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

[Collection(PoolBlockMarksCollection.Name)]
public sealed class PooledPartsLoaderTests : IDisposable
{
    private const string RegistrationMark = "POOL_BLOCK_REGISTRATION_MARK";
    private const string JsonTypeId = "pool-fixture-json";
    private const string EchoId = "pool-fixture.echo";
    private const string TriggerRegistrationMark = "POOL_TRIGGER_REGISTRATION_MARK";
    private const string TriggerOnlyId = "trigger-only";

    private readonly PooledPartsRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public void A_pooled_owner_s_block_registration_is_not_constructed_in_the_backend_at_boot()
    {
        using var mark = new EnvironmentMark(RegistrationMark);
        var root = rig.StageInstallRoot("PluginForPool", "PluginForPool.dll", PooledPartsRig.FixtureTypeId);
        var ledger = new NativeBootLedger();
        var loader = rig.Loader(PooledPartsRig.FixtureTypeId);

        var (_, _, registrations, _, _, _) = loader.Load([root], ledger);

        registrations.Should().BeEmpty();
        ledger.Occurrences.Should().BeEmpty("a construction would have declined the whole plugin");
        var owner = loader.PooledPartsOwners.Should().ContainSingle().Subject;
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

        loader.PooledPartsOwners.Should().ContainSingle().Which.Version.Should().Be(PooledPartsRig.Version);
    }

    [Fact]
    public void A_pooled_owner_s_block_registration_is_not_constructed_in_the_backend_at_a_hot_install()
    {
        using var mark = new EnvironmentMark(RegistrationMark);
        var directory = rig.StageInstall("PluginForPool", "PluginForPool.dll", JsonTypeId);

        var load = rig.Loader(JsonTypeId).LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        load.DeclineReason.Should().BeNull();
        load.Factory.Should().NotBeNull();
        load.Blocks.Should().BeEmpty();
        load.PooledOwner.Should().NotBeNull();
        load.PooledOwner!.AssemblyPath.Should().Be(Path.GetFullPath(Path.Combine(directory, "PluginForPool.dll")));
        load.PooledOwner.PluginTypeId.Should().Be(JsonTypeId);
        load.PooledOwner.RequestedFallback.Hosts.Should().Equal("example.org");
        load.BootOnlyParts.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeFalse();
    }

    [Fact]
    public void A_pooled_owner_s_block_registration_is_not_constructed_in_the_backend_by_the_install_gate()
    {
        using var mark = new EnvironmentMark(RegistrationMark);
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
        loader.PooledPartsOwners.Should().BeEmpty();
        ledger.BootOnlyPartsOf(PooledPartsRig.FixtureTypeId)!.Loaded.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeTrue();
    }

    [Fact]
    public void No_boot_only_block_kind_is_recorded_for_a_pooled_owner_at_boot()
    {
        var root = rig.StageInstallRoot("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var ledger = new NativeBootLedger();

        rig.Loader("lazy-dependency").Load([root], ledger);

        var loaded = ledger.BootOnlyPartsOf("lazy-dependency")?.Loaded ?? BootOnlyPartKinds.None;
        loaded.Should().Be(BootOnlyPartKinds.None, "no part of a pooled owner is boot-only");
    }

    [Fact]
    public void A_pooled_owner_s_subscriber_types_are_not_wrapped_in_the_backend()
    {
        var root = rig.StageInstallRoot("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var directory = rig.StageInstall("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var manifest = InstalledPluginManifest.TryRead(directory)!;

        var (_, _, _, pooledSubscribers, _, _) = rig.Loader("lazy-dependency").Load([root], new NativeBootLedger());
        var (_, _, _, inProcessSubscribers, _, _) = rig.Loader().Load([root], new NativeBootLedger());
        var pooledLoad = rig.Loader("lazy-dependency").LoadInstalledNativeFactory(manifest);
        var inProcessLoad = rig.Loader().LoadInstalledNativeFactory(manifest);

        inProcessSubscribers.Should().NotBeEmpty();
        inProcessLoad.AlertSubscribers.Should().NotBeEmpty();
        pooledSubscribers.Should().BeEmpty();
        pooledLoad.AlertSubscribers.Should().BeEmpty();
        pooledLoad.PooledOwner.Should().NotBeNull();
        pooledLoad.DeclaresPooledParts.Should().BeTrue();
    }

    [Fact]
    public void No_subscriber_kind_is_recorded_or_named_pending_for_a_pooled_owner()
    {
        var root = rig.StageInstallRoot("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var directory = rig.StageInstall("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var pooledLedger = new NativeBootLedger();
        var inProcessLedger = new NativeBootLedger();

        rig.Loader("lazy-dependency").Load([root], pooledLedger);
        rig.Loader().Load([root], inProcessLedger);
        var load = rig.Loader("lazy-dependency").LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        inProcessLedger.BootOnlyPartsOf("lazy-dependency")!.Loaded.HasFlag(BootOnlyPartKinds.AlertSubscribers).Should().BeTrue();
        (pooledLedger.BootOnlyPartsOf("lazy-dependency")?.Loaded ?? BootOnlyPartKinds.None).HasFlag(BootOnlyPartKinds.AlertSubscribers).Should().BeFalse();
        load.BootOnlyParts.HasFlag(BootOnlyPartKinds.AlertSubscribers).Should().BeFalse();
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
        loader.PooledPartsOwners.Should().ContainSingle().Which.PluginTypeId.Should().Be("blocks-only");
    }

    [Fact]
    public void Each_load_answers_the_owners_of_that_load_only()
    {
        var root = rig.StageInstallRoot("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-only");
        var loader = rig.Loader("blocks-only");
        loader.Load([root], new NativeBootLedger());

        loader.Load([Path.Combine(root, "missing")], new NativeBootLedger());

        loader.PooledPartsOwners.Should().BeEmpty();
    }

    [Fact]
    public void A_pooled_owner_s_trigger_registration_is_not_constructed_in_the_backend()
    {
        using var mark = new EnvironmentMark(TriggerRegistrationMark);
        var root = rig.StageInstallRoot("PluginForPool", "PluginForPool.dll", PooledPartsRig.FixtureTypeId);
        var pooledLedger = new NativeBootLedger();
        var inProcessLedger = new NativeBootLedger();

        var (_, _, _, _, triggerRegistrations, _) = rig.Loader(PooledPartsRig.FixtureTypeId).Load([root], pooledLedger);
        rig.Loader().Load([root], inProcessLedger);

        triggerRegistrations.Should().BeEmpty();
        pooledLedger.Occurrences.Should().BeEmpty("a construction would have declined the whole plugin");
        inProcessLedger.Occurrences.Should().NotBeEmpty("the same mark declines an owner that runs in the backend");
    }

    [Fact]
    public async Task A_pooled_owner_with_triggers_and_no_block_registration_is_recorded_described_and_registered()
    {
        var root = rig.StageInstallRoot("PluginWithTrigger", "PluginWithTrigger.dll", TriggerOnlyId);
        var loader = rig.Loader(TriggerOnlyId);
        var (_, _, registrations, _, triggerRegistrations, _) = loader.Load([root], new NativeBootLedger());
        var owner = loader.PooledPartsOwners.Should().ContainSingle().Subject;
        rig.Paths.Select(TriggerOnlyId, new PluginAssemblyPathSelection.Resolved(owner.AssemblyPath, null, false));
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor([], [PooledTriggerFactoryTests.Descriptor("fixture.trigger")], []));

        await rig.Registrar(loader.PooledPartsOwners).RegisterAtBootAsync(CancellationToken.None);

        registrations.Should().BeEmpty();
        triggerRegistrations.Should().BeEmpty();
        rig.Types.PartsCalls.Should().ContainSingle().Which.AssemblyPath.Should().Be(owner.AssemblyPath);
        rig.TriggerTypes.Find("fixture.trigger").Should().BeOfType<PooledTriggerFactory>();
    }

    [Fact]
    public void A_pooled_owner_with_triggers_and_no_block_registration_is_declared_at_a_hot_install()
    {
        var directory = rig.StageInstall("PluginWithTrigger", "PluginWithTrigger.dll", TriggerOnlyId);

        var load = rig.Loader(TriggerOnlyId).LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        load.PooledOwner.Should().NotBeNull();
        load.DeclaresPooledParts.Should().BeTrue();
        load.PooledOwner!.PluginTypeId.Should().Be(TriggerOnlyId);
    }

    [Fact]
    public void A_pooled_owner_stays_marked_instanceless_as_before()
    {
        var root = rig.StageInstallRoot("PluginWithTrigger", "PluginWithTrigger.dll", TriggerOnlyId);

        var (factories, _, _, _, _, instanceless) = rig.Loader(TriggerOnlyId).Load([root], new NativeBootLedger());

        factories.Should().BeEmpty();
        instanceless.Should().Contain(TriggerOnlyId);
    }

    [Fact]
    public void No_trigger_kind_is_recorded_or_named_pending_for_a_pooled_owner()
    {
        var root = rig.StageInstallRoot("PluginWithTrigger", "PluginWithTrigger.dll", TriggerOnlyId);
        var directory = rig.StageInstall("PluginWithTrigger", "PluginWithTrigger.dll", TriggerOnlyId);
        var pooledLedger = new NativeBootLedger();
        var inProcessLedger = new NativeBootLedger();

        rig.Loader(TriggerOnlyId).Load([root], pooledLedger);
        rig.Loader().Load([root], inProcessLedger);
        var load = rig.Loader(TriggerOnlyId).LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(directory)!);

        inProcessLedger.BootOnlyPartsOf(TriggerOnlyId)!.Loaded.HasFlag(BootOnlyPartKinds.Triggers).Should().BeTrue();
        (pooledLedger.BootOnlyPartsOf(TriggerOnlyId)?.Loaded ?? BootOnlyPartKinds.None).HasFlag(BootOnlyPartKinds.Triggers).Should().BeFalse();
        load.BootOnlyParts.HasFlag(BootOnlyPartKinds.Triggers).Should().BeFalse();
    }

    private static string InstallDirectoryOf(string root) => InstalledPluginManifest.ScanInstallRoot(root).Single().DirectoryPath;
}
