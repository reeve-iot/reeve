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
    private const string Counting = "blocks-only.counting";
    private const string Naming = "blocks-only.naming";
    private const string Target = "2.0.0";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PooledPartsRig rig = new(BlocksOnlyId, "lazy-dependency");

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
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor([changed, .. parts.Blocks.Where(block => block != counting)]));

        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live("2.1.0"));
        completed.BootOnlyPartsPending.Should().BeFalse();
        completed.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
        rig.Blocks.Find(Counting).Should().NotBeSameAs(before);
        rig.Blocks.Find(Counting)!.Inputs.Single().Type.Should().Be(PortValueType.String);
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
        rig.Records.Read(BlocksOnlyId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version));
        registrar.IsLate(BlocksOnlyId).Should().BeFalse();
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
