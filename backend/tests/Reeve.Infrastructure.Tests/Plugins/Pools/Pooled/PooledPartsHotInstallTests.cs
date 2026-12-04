using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPartsHotInstallTests : IDisposable
{
    private const string BlocksOnlyId = "blocks-only";
    private const string TriggerOnlyId = "trigger-only";
    private const string FixtureTriggerId = "fixture.trigger";
    private const string Counting = "blocks-only.counting";
    private const string Naming = "blocks-only.naming";
    private const string Target = "3.1.0";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PooledPartsRig rig = new(BlocksOnlyId, "lazy-dependency", "discovery-matcher-fixture", TriggerOnlyId);

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task A_first_install_of_a_pooled_owner_swaps_its_described_blocks_in()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), rig.Registrar());
        rig.Blocks.OwnedBy(BlocksOnlyId).Should().BeEmpty();

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        outcome.Blocks.Should().NotBeNull();
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        rig.Blocks.Find(Counting).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.Blocks.Find(Naming).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.Blocks.OwnerOf(Counting).Should().Be(BlocksOnlyId);
        rig.Types.PartsCalls.Should().ContainSingle().Which.AssemblyPath.Should().Be(DllOf(directory, BlocksOnlyId));
    }

    [Fact]
    public async Task A_block_only_pooled_type_is_instanceless_and_its_registration_answers_ok()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        outcome.Instanceless.Should().BeTrue();
        rig.Plugins.IsInstanceless(BlocksOnlyId).Should().BeTrue();
        completed.Result.Should().Be(new CallResult.Ok(Target));
    }

    [Fact]
    public async Task An_update_with_a_changed_shape_replaces_the_blocks_and_does_not_ask_for_a_restart()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        var before = rig.Blocks.Find(Counting)!;
        var parts = await DescribeAsync(directory, BlocksOnlyId);
        var counting = parts.Blocks.Single(block => block.BlockTypeId == Counting);
        var changed = counting with { Inputs = [counting.Inputs[0] with { Type = "String" }] };
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor([changed, .. parts.Blocks.Where(block => block != counting)], parts.Triggers, parts.AlertSubscribers));

        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live("2.1.0"));
        completed.BootOnlyPartsPending.Should().BeFalse();
        completed.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
        rig.Blocks.Find(Counting).Should().NotBeSameAs(before);
        rig.Blocks.Find(Counting)!.Inputs.Single().Type.Should().Be(PortValueType.String);
    }

    [Fact]
    public async Task A_refused_update_removes_the_previous_blocks_and_records_the_refusal()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.Blocks.OwnedBy(BlocksOnlyId).Should().NotBeEmpty();
        var parts = await DescribeAsync(directory, BlocksOnlyId);
        var counting = parts.Blocks.Single(block => block.BlockTypeId == Counting);
        var unreadable = counting with { Inputs = [counting.Inputs[0] with { Type = "NotAType" }] };
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor([unreadable, .. parts.Blocks.Where(block => block != counting)], parts.Triggers, parts.AlertSubscribers));

        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        completed.BlocksOutcome.Version.Should().Be("2.1.0");
        completed.BlocksOutcome.Reason.Should().Contain(Counting);
        completed.BootOnlyPartsPending.Should().BeFalse();
        rig.Blocks.OwnedBy(BlocksOnlyId).Should().BeEmpty();
        rig.Blocks.Find(Counting).Should().BeNull();
    }

    [Theory]
    [InlineData(PluginCallCodes.FactoryFailed)]
    [InlineData(PluginCallCodes.TypeNotFound)]
    [InlineData(PluginCallCodes.HostTypeMissing)]
    public async Task An_update_the_pool_refuses_to_describe_removes_the_previous_blocks_and_does_not_go_late(string code)
    {
        var directory = Stage(BlocksOnlyId);
        var registrar = rig.Registrar();
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), registrar);
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(new PooledPluginCallException(code, "the pool refused"));

        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        completed.BlocksOutcome.Reason.Should().Contain("the pool refused");
        rig.Blocks.OwnedBy(BlocksOnlyId).Should().BeEmpty();
        registrar.IsLate(BlocksOnlyId).Should().BeFalse();
    }

    [Fact]
    public async Task The_hot_install_verdict_names_no_block_kind_for_a_pooled_owner()
    {
        var directory = Stage("lazy-dependency", "PluginWithLazyDependency", "PluginWithLazyDependency.dll");
        var native = rig.NativeRegistrar(rig.Loader("lazy-dependency"), rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        completed.PendingBootOnlyPartKinds.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeFalse();
    }

    [Fact]
    public async Task A_hot_install_whose_describe_fails_is_not_swapped_and_registers_late_when_a_replica_is_published()
    {
        var directory = Stage(BlocksOnlyId);
        var parts = await DescribeAsync(directory, BlocksOnlyId);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        var registrar = rig.Registrar();
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), registrar);

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        completed.BlocksOutcome.Version.Should().Be(Target);
        rig.Blocks.Find(Counting).Should().BeNull();
        registrar.IsLate(BlocksOnlyId).Should().BeTrue();

        rig.Types.Parts = (_, _, _) => Task.FromResult(parts);
        rig.Replicas.Publish();
        await registrar.RegisterLateAsync(CancellationToken.None).WaitAsync(HangGuard);

        rig.Blocks.Find(Counting).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.Records.Read(BlocksOnlyId).Blocks.Should().Be(BlockSwapOutcome.Live(Target));
        registrar.IsLate(BlocksOnlyId).Should().BeFalse();
    }

    [Fact]
    public async Task A_late_owner_of_a_hot_install_carries_the_install_s_target_version_not_the_manifest_s()
    {
        var directory = Stage(BlocksOnlyId);
        var parts = await DescribeAsync(directory, BlocksOnlyId);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        var registrar = rig.Registrar();
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), registrar);
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        rig.Types.Parts = (_, _, _) => Task.FromResult(parts);
        rig.Replicas.Publish();
        await registrar.RegisterLateAsync(CancellationToken.None).WaitAsync(HangGuard);

        rig.Records.Read(BlocksOnlyId).Blocks.Should().Be(BlockSwapOutcome.Live(Target));
        rig.Ledger.BootOnlyPartsOf(BlocksOnlyId)!.TryGetVersion(BootOnlyPartKinds.WorkflowBlocks, out var ledgerVersion).Should().BeTrue();
        ledgerVersion.Should().Be(Target);
    }

    [Fact]
    public async Task A_hot_install_of_a_type_drops_the_late_entry_of_its_earlier_install()
    {
        var directory = Stage(BlocksOnlyId);
        var parts = await DescribeAsync(directory, BlocksOnlyId);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        var registrar = rig.Registrar();
        var native = rig.NativeRegistrar(rig.Loader(BlocksOnlyId), registrar);
        await (await native.RegisterFromDirectoryAsync(directory, "3.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        registrar.IsLate(BlocksOnlyId).Should().BeTrue();

        rig.Types.Parts = (_, _, _) => Task.FromResult(parts);
        var completed = await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None))
            .AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        registrar.IsLate(BlocksOnlyId).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_to_an_assembly_without_block_registrations_removes_the_old_blocks_live()
    {
        const string typeId = "discovery-matcher-fixture";
        var blocksDirectory = Stage(typeId);
        var native = rig.NativeRegistrar(rig.Loader(typeId), rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(blocksDirectory, "1.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.Blocks.OwnedBy(typeId).Should().NotBeEmpty();

        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, "2.0.0", false));
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor([], [], []));
        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, "2.0.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live("2.0.0"));
        rig.Blocks.OwnedBy(typeId).Should().BeEmpty();
        completed.PendingBootOnlyPartKinds.HasFlag(BootOnlyPartKinds.WorkflowBlocks).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_to_an_assembly_without_block_registrations_removes_the_old_blocks_without_asking_the_pool()
    {
        const string typeId = "discovery-matcher-fixture";
        var blocksDirectory = Stage(typeId);
        var native = rig.NativeRegistrar(rig.Loader(typeId), rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(blocksDirectory, "1.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        var callsBefore = rig.Types.PartsCalls.Count;

        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, "2.0.0", false));
        rig.Types.Parts = (_, _, _) => throw new InvalidOperationException("the pool is not running");
        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, "2.0.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live("2.0.0"));
        rig.Blocks.OwnedBy(typeId).Should().BeEmpty();
        rig.Types.PartsCalls.Should().HaveCount(callsBefore);
    }

    [Fact]
    public async Task A_pooled_type_without_block_registrations_that_owns_no_blocks_is_not_described_and_drops_its_late_entry()
    {
        const string typeId = "discovery-matcher-fixture";
        var registrar = rig.Registrar();
        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, Target, false));
        var native = rig.NativeRegistrar(rig.Loader(typeId), registrar);

        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, Target, CancellationToken.None);

        outcome.Blocks.Should().BeNull();
        rig.Types.PartsCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_owner_that_does_not_run_in_a_pool_registers_its_blocks_as_before()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Loader(), rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        rig.Blocks.Find(Counting).Should().BeAssignableTo<IPluginScopedBlockFactory>().Which.Should().NotBeOfType<PooledWorkflowBlockFactory>();
        rig.Types.PartsCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_hot_install_of_a_pooled_owner_with_triggers_and_no_block_or_subscriber_registers_them_when_its_commit_runs()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Loader(TriggerOnlyId), rig.Registrar());
        using var sync = rig.Reloader.SubscribeSyncRequests();

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);

        outcome.Blocks.Should().BeNull();
        outcome.AlertSubscribers.Should().BeNull();
        outcome.SwapsParts.Should().BeTrue();
        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull("the types are written by the install's commit");

        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeOfType<PooledTriggerFactory>();
        completed.Result.Should().Be(new CallResult.Ok(Target));
        completed.BootOnlyPartsPending.Should().BeFalse();
        completed.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
        sync.TryTake().Should().BeTrue();
        rig.Reloader.DrainTypeRestarts().Should().Equal(FixtureTriggerId);
    }

    [Fact]
    public async Task A_superseded_hot_install_registers_no_trigger_type()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Loader(TriggerOnlyId), rig.Registrar());
        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);

        var completed = await outcome.AfterInstanceCallsAsync([], _ => false);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull();
        rig.Reloader.DrainTypeRestarts().Should().BeEmpty();
        completed.Result.Should().Be(new CallResult.NotApplicable());
    }

    [Fact]
    public async Task An_activation_shortfall_registers_no_trigger_type()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Loader(TriggerOnlyId), rig.Registrar());
        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var failed = new ActivationCall(CallKind.Registration, new FaultSubject.Registration(TriggerOnlyId), new CallResult.Failed("boom", Target));

        _ = await outcome.AfterInstanceCallsAsync([failed], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull();
    }

    [Fact]
    public async Task A_refused_update_with_an_activation_shortfall_keeps_the_installed_trigger_types()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Loader(TriggerOnlyId), rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, "1.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        var installed = rig.TriggerTypes.Find(FixtureTriggerId);
        installed.Should().NotBeNull();
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(
            new PooledPluginCallException(PluginCallCodes.FactoryFailed, "The pool refuses the type."));
        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var failed = new ActivationCall(CallKind.Registration, new FaultSubject.Registration(TriggerOnlyId), new CallResult.Failed("boom", Target));

        _ = await outcome.AfterInstanceCallsAsync([failed], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeSameAs(installed);
    }

    [Fact]
    public async Task An_update_to_an_assembly_with_no_part_removes_the_old_trigger_types_without_asking_the_pool()
    {
        const string typeId = "discovery-matcher-fixture";
        var directory = Stage(typeId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Loader(typeId), rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, "1.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.TriggerTypes.Find(FixtureTriggerId).Should().NotBeNull();
        var callsBefore = rig.Types.PartsCalls.Count;

        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, "2.0.0", false));
        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, "2.0.0", CancellationToken.None);
        await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull();
        rig.Types.PartsCalls.Should().HaveCount(callsBefore);
    }

    [Fact]
    public async Task A_hot_install_of_a_pooled_owner_swaps_its_described_subscribers_in_when_its_commit_runs()
    {
        const string typeId = "lazy-dependency";
        var directory = Stage(typeId, "PluginWithLazyDependency", "PluginWithLazyDependency.dll");
        var native = rig.NativeRegistrar(rig.Loader(typeId), rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);

        outcome.AlertSubscribers.Should().NotBeNull();
        rig.AlertSubscribers.Replacements.Should().BeEmpty("the slots are replaced by the install's commit");

        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.AlertSubscribersOutcome.Should().Be(AlertSubscriberSwapOutcome.Live(Target));
        var swapped = rig.AlertSubscribers.Replacements.Should().ContainSingle().Subject.Types;
        swapped.Should().ContainSingle().Which.Should().Match<PluginAlertSubscriberType>(entry =>
            entry.Type == typeof(PooledAlertSubscriber) && entry.Name.EndsWith("LazyDependencyAlertSubscriber") && entry.Pooled!.PluginTypeId == typeId);
        completed.BootOnlyPartsPending.Should().BeFalse();
        completed.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public async Task An_update_with_no_part_withdraws_the_slots_a_pooled_owner_holds()
    {
        const string typeId = "discovery-matcher-fixture";
        rig.AlertSubscribers.Holding.Add(typeId);
        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, Target, false));
        var native = rig.NativeRegistrar(rig.Loader(typeId), rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        rig.Types.PartsCalls.Should().BeEmpty();
        rig.AlertSubscribers.Replacements.Should().ContainSingle().Which.Types.Should().BeEmpty();
        completed.AlertSubscribersOutcome.Should().Be(AlertSubscriberSwapOutcome.Live(Target));
    }

    private string Stage(string typeId, string fixture = "PluginWithBlocksOnly", string dll = "PluginWithBlocksOnly.dll")
    {
        var directory = rig.StageInstall(fixture, dll, typeId);
        var path = Path.GetFullPath(Path.Combine(directory, dll));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(path, Target, false));
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginTypeDescriber().Describe(new DescribeTypeRequest(path, typeId)).Parts);
        return directory;
    }

    private static string DllOf(string directory, string typeId) =>
        Path.GetFullPath(Path.Combine(directory, typeId == BlocksOnlyId ? "PluginWithBlocksOnly.dll" : "PluginWithLazyDependency.dll"));

    private async Task<PluginPartsDescriptor> DescribeAsync(string directory, string typeId) =>
        await rig.Types.Parts(typeId, DllOf(directory, typeId), CancellationToken.None);
}
