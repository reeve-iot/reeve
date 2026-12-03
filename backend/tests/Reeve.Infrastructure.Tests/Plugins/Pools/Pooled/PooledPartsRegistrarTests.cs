using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPartsRegistrarTests : IDisposable
{
    private const string EchoId = "pool-fixture.echo";
    private const string SuspendingId = "pool-fixture.suspending";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PooledPartsRig rig = new(PooledPartsRig.FixtureTypeId);

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task A_pooled_owner_registers_its_blocks_from_the_description()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var registrar = rig.Registrar([owner]);

        registrar.IsHolding.Should().BeTrue();
        await registrar.RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.Blocks.OwnerOf(EchoId).Should().Be(PooledPartsRig.FixtureTypeId);
        rig.Types.PartsCalls.Should().ContainSingle().Which.Should().Be((PooledPartsRig.FixtureTypeId, owner.AssemblyPath));
        registrar.BootPassEnded.Should().BeTrue();
        registrar.IsHolding.Should().BeFalse();
    }

    [Fact]
    public async Task The_ledger_and_the_block_outcome_of_a_pooled_owner_carry_the_installed_version()
    {
        var owner = rig.Owner(version: "4.2.0");
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));

        await rig.Registrar([owner]).RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live("4.2.0"));
        var parts = rig.Ledger.BootOnlyPartsOf(PooledPartsRig.FixtureTypeId)!;
        parts.TryGetVersion(BootOnlyPartKinds.WorkflowBlocks, out var version).Should().BeTrue();
        version.Should().Be("4.2.0");
    }

    [Fact]
    public async Task A_pooled_block_that_controls_flow_is_refused_alone_with_the_reason()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(
            PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), PooledPartsRig.FixtureBlock(SuspendingId)));

        await rig.Registrar([owner]).RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find(SuspendingId).Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, [SuspendingId]));
        rig.BlockLogCapture.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain(SuspendingId).And.Contain("CanSuspend");
    }

    [Fact]
    public async Task A_block_with_an_unregistered_port_type_refuses_all_blocks_of_its_owner()
    {
        var owner = rig.Owner();
        var unregistered = PooledPartsRig.FixtureBlock(EchoId) with
        {
            BlockTypeId = "pool-fixture.unregistered",
            Inputs = [PooledPartsRig.FixtureBlock(EchoId).Inputs[0] with { Type = "Gadget" }],
        };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), unregistered));

        await rig.Registrar([owner]).RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().BeNull();
        rig.Blocks.Find("pool-fixture.unregistered").Should().BeNull();
        var outcome = rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!;
        outcome.Result.Should().Be(PartSwapResult.NotSwapped);
        outcome.Reason.Should().Contain("pool-fixture.unregistered");
        rig.Log.At(LogLevel.Error).Should().Contain(line => line.Contains("pool-fixture.unregistered") && line.Contains(PooledPartsRig.FixtureTypeId));
    }

    [Fact]
    public async Task A_port_type_text_the_parser_rejects_refuses_all_blocks_of_its_owner()
    {
        var owner = rig.Owner();
        var broken = PooledPartsRig.FixtureBlock(EchoId) with
        {
            BlockTypeId = "pool-fixture.broken",
            Inputs = [PooledPartsRig.FixtureBlock(EchoId).Inputs[0] with { Type = "Collection<" }],
        };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), broken));

        await rig.Registrar([owner]).RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().BeNull();
        var outcome = rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!;
        outcome.Result.Should().Be(PartSwapResult.NotSwapped);
        outcome.Reason.Should().Contain("pool-fixture.broken").And.Contain("Text");
    }

    [Fact]
    public async Task A_pooled_block_with_an_input_and_an_output_of_one_name_is_refused_alone_naming_the_port()
    {
        var owner = rig.Owner();
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var shared = echo with { BlockTypeId = "pool-fixture.shared", Outputs = [echo.Outputs[0] with { Name = "Text" }] };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(echo, shared));

        await rig.Registrar([owner]).RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("pool-fixture.shared").Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["pool-fixture.shared"]));
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("pool-fixture.shared").And.Contain("'Text'");
    }

    public static TheoryData<string, PluginAssemblyPathSelection, string> UnusableSelections => new()
    {
        { "refused", new PluginAssemblyPathSelection.Refused(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest), null), "refused" },
        { "missing", new PluginAssemblyPathSelection.Missing(false), "no installed assembly" },
        { "another file", new PluginAssemblyPathSelection.Resolved(Path.Combine(Path.GetTempPath(), "another", "PluginForPool.dll"), null, false), "another installed assembly" },
    };

    [Theory]
    [MemberData(nameof(UnusableSelections))]
    public async Task An_owner_whose_installed_assembly_is_refused_missing_or_another_file_gets_no_blocks_and_no_pool_call(
        string _, PluginAssemblyPathSelection selection, string outcomeText)
    {
        var owner = rig.Owner();
        rig.Paths.Select(owner.PluginTypeId, selection);

        await rig.Registrar([owner]).RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Types.PartsCalls.Should().BeEmpty();
        rig.Blocks.GetAll().Should().BeEmpty();
        rig.Log.At(LogLevel.Error).Should().Contain(line =>
            line.Contains(PooledPartsRig.FixtureTypeId) && line.Contains(outcomeText));
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Result.Should().Be(PartSwapResult.NotSwapped);
    }

    [Fact]
    public async Task An_owner_whose_description_is_stored_registers_without_a_pool()
    {
        var owner = rig.Owner();
        var hash = await PluginAssemblyShaHasher.ComputeAsync(owner.AssemblyPath, CancellationToken.None);
        var stored = new PluginTypeDescriptor(
            PooledPartsRig.FixtureTypeId, null, PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        store.FindAsync(PoolIds.Default, PooledPartsRig.FixtureTypeId, hash, Arg.Any<CancellationToken>()).Returns(stored);
        var types = new PooledPluginTypes(
            store, rig.Replicas, new PoolCalls(() => rig.Replicas), new PooledBindings(), rig.Time,
            Options.Create(new PluginPoolsOptions { Default = { Types = [PooledPartsRig.FixtureTypeId] } }), PooledEgressParts.WithoutGates);

        await rig.Registrar([owner], types).RegisterAtBootAsync([owner], CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Replicas.TryGetLocal(PoolIds.Default).Should().BeNull("no replica was ever published");
    }

    [Fact]
    public async Task The_boot_pass_ends_at_the_describe_budget_and_the_late_owner_registers_on_the_next_replica()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner]);
        var mode = "hang";
        rig.Types.Parts = (_, _, cancellationToken) => mode switch
        {
            "hang" => HangAsync(cancellationToken),
            "fail" => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning()),
            _ => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId))),
        };

        var boot = registrar.RegisterAtBootAsync([owner], CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        registrar.BootPassEnded.Should().BeFalse();
        rig.Time.Advance(PooledPluginTypes.DescribeBudget);
        await boot.WaitAsync(HangGuard);

        registrar.BootPassEnded.Should().BeTrue();
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeTrue();
        rig.Log.At(LogLevel.Error).Should().Contain(line => line.Contains(PooledPartsRig.FixtureTypeId) && line.Contains("not registered at boot"));
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Result.Should().Be(PartSwapResult.NotSwapped);
        rig.Blocks.Find(EchoId).Should().BeNull();

        mode = "fail";
        var first = rig.Replicas.Publish();
        var late = registrar.RegisterLateAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        await rig.Types.WaitForCallAsync(HangGuard);
        late.IsCompleted.Should().BeFalse("the owner stays late while the replica cannot describe");

        mode = "answer";
        await rig.Replicas.LoseAsync(first);
        rig.Replicas.Publish();
        await late.WaitAsync(HangGuard);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version));
    }

    [Fact]
    public void Without_pooled_owners_the_boot_pass_has_ended_from_construction()
    {
        var registrar = rig.Registrar([]);

        registrar.BootPassEnded.Should().BeTrue();
        registrar.IsHolding.Should().BeFalse();
    }

    [Fact]
    public async Task The_boot_pass_does_nothing_in_safe_mode()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner], safeMode: true);
        var loadResult = new PluginLoadResult(
            PluginBootFactories.None, new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), [], [], [],
            new HashSet<string>())
        {
            PooledBlockOwners = [owner],
        };
        using var pass = new PooledPartsBootPass(
            registrar, loadResult, new SafeModeState(true, "test"), new RecordingLog<PooledPartsBootPass>());

        await pass.StartAsync(CancellationToken.None);
        await pass.ExecuteTask!.WaitAsync(HangGuard);

        rig.Types.PartsCalls.Should().BeEmpty();
        rig.Blocks.GetAll().Should().BeEmpty();
        registrar.IsHolding.Should().BeFalse("safe mode suspends execution by itself");
    }

    [Fact]
    public async Task The_boot_pass_registers_the_owners_of_the_boot_load()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var registrar = rig.Registrar([owner]);
        var loadResult = new PluginLoadResult(
            PluginBootFactories.None, new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), [], [], [],
            new HashSet<string>())
        {
            PooledBlockOwners = [owner],
        };
        using var pass = new PooledPartsBootPass(
            registrar, loadResult, new SafeModeState(false, null), new RecordingLog<PooledPartsBootPass>());

        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Records.Changed += typeId =>
        {
            if (typeId == PooledPartsRig.FixtureTypeId)
            {
                recorded.TrySetResult();
            }
        };

        await pass.StartAsync(CancellationToken.None);
        await recorded.Task.WaitAsync(HangGuard);

        registrar.IsHolding.Should().BeFalse();
        rig.Blocks.Find(EchoId).Should().NotBeNull();
        await pass.StopAsync(CancellationToken.None);
    }

    private static async Task<PluginPartsDescriptor> HangAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }
}
