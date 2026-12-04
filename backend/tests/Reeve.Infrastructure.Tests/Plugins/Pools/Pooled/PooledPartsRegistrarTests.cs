using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginAbstractions;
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
        await registrar.RegisterAtBootAsync(CancellationToken.None);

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

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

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

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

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

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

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

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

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

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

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

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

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
            Options.Create(new PluginPoolsOptions { Default = { Types = [PooledPartsRig.FixtureTypeId] } }), PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(new PluginsOptions()), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));

        await rig.Registrar([owner], types).RegisterAtBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Replicas.TryGetLocal(PoolIds.Default).Should().BeNull("no replica was ever published");
    }

    [Fact]
    public async Task A_boot_owner_whose_gate_wait_passes_the_budget_is_not_recorded_as_a_pool_that_did_not_describe()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner]);
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        using var held = await rig.Gate.EnterAsync(PooledPartsRig.FixtureTypeId, CancellationToken.None);

        var boot = registrar.RegisterAtBootAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        rig.Time.Advance(PooledPluginTypes.DescribeBudget);
        await boot.WaitAsync(HangGuard);

        var outcome = rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!;
        outcome.Result.Should().Be(PartSwapResult.NotSwapped);
        outcome.Reason.Should().NotContain("did not describe");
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

        var boot = registrar.RegisterAtBootAsync(CancellationToken.None);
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
        using var pass = new PooledPartsBootPass(
            registrar, new SafeModeState(true, "test"), rig.Time, new RecordingLog<PooledPartsBootPass>());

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
        using var pass = new PooledPartsBootPass(
            registrar, new SafeModeState(false, null), rig.Time, new RecordingLog<PooledPartsBootPass>());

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
        await WhenHoldEndsAsync(registrar).WaitAsync(HangGuard);

        registrar.IsHolding.Should().BeFalse();
        rig.Blocks.Find(EchoId).Should().NotBeNull();
        await pass.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_boot_pass_logs_an_unexpected_failure_of_the_late_pass_and_registers_the_late_owner_afterwards()
    {
        var owner = rig.Owner();
        var echo = PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId));
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        var registrar = rig.Registrar([owner]);
        var log = new RecordingLog<PooledPartsBootPass>();
        using var pass = new PooledPartsBootPass(registrar, new SafeModeState(false, null), rig.Time, log);
        var notSwapped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failOnce = true;
        rig.Records.Changed += typeId =>
        {
            if (typeId != PooledPartsRig.FixtureTypeId || rig.Records.Read(typeId).Blocks is not { } outcome)
            {
                return;
            }

            if (!outcome.Swapped)
            {
                notSwapped.TrySetResult();
                return;
            }

            if (failOnce)
            {
                failOnce = false;
                throw new InvalidOperationException("a subscriber failed");
            }

            live.TrySetResult();
        };

        await pass.StartAsync(CancellationToken.None);
        await notSwapped.Task.WaitAsync(HangGuard);
        rig.Types.Parts = (_, _, _) => Task.FromResult(echo);
        rig.Replicas.Publish();
        await log.WhenLoggedAsync(LogLevel.Error).WaitAsync(HangGuard);
        using var stopAdvancing = new CancellationTokenSource();
        var advancing = Task.Run(async () =>
        {
            while (!stopAdvancing.IsCancellationRequested && !live.Task.IsCompleted)
            {
                rig.Time.Advance(PooledPartsBootPass.FailureBackoff);
                await Task.Yield();
            }
        });
        try
        {
            await live.Task.WaitAsync(HangGuard);
        }
        finally
        {
            await stopAdvancing.CancelAsync();
            await advancing;
        }

        await WhenNoLongerLateAsync(registrar, PooledPartsRig.FixtureTypeId).WaitAsync(HangGuard);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        log.At(LogLevel.Error).Should().ContainSingle();
        await pass.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_late_owner_racing_a_hot_install_of_a_newer_version_leaves_the_newer_blocks_and_record()
    {
        var stale = rig.Owner(version: "1.0.0");
        var registrar = rig.Registrar([stale]);
        var echo = PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId));
        var staleAnswer = new TaskCompletionSource<PluginPartsDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleFails = true;
        rig.Types.Parts = (_, path, _) => path != stale.AssemblyPath
            ? Task.FromResult(echo)
            : staleFails ? Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning()) : staleAnswer.Task;
        await registrar.RegisterAtBootAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeTrue();

        staleFails = false;
        rig.Replicas.Publish();
        var late = registrar.RegisterLateAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        var newer = rig.Owner(path: PooledPartsRig.BlocksOnlyPath, version: "2.0.0");
        var swap = await registrar.PrepareAsync(newer, "2.0.0", BootOnlyPartKinds.None, CancellationToken.None);
        swap.Blocks!.Complete([], null, RegistryCommits.Immediate);
        staleAnswer.SetResult(echo);
        await late.WaitAsync(HangGuard);

        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>().Which.Owner.AssemblyPath.Should().Be(newer.AssemblyPath);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live("2.0.0"));
        rig.Ledger.BootOnlyPartsOf(PooledPartsRig.FixtureTypeId)!.TryGetVersion(BootOnlyPartKinds.WorkflowBlocks, out var version).Should().BeTrue();
        version.Should().Be("2.0.0");
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_late_owner_whose_describe_ends_after_the_uninstall_registers_and_records_nothing()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner]);
        var echo = PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId));
        var answer = new TaskCompletionSource<PluginPartsDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fails = true;
        rig.Types.Parts = (_, _, _) => fails ? Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning()) : answer.Task;
        await registrar.RegisterAtBootAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        fails = false;
        rig.Replicas.Publish();
        var late = registrar.RegisterLateAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);

        Uninstall(registrar);
        answer.SetResult(echo);
        await late.WaitAsync(HangGuard);

        rig.Blocks.Find(EchoId).Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().BeNull();
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task An_uninstalled_type_s_late_entry_is_never_registered_or_logged_again()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner]);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        await registrar.RegisterAtBootAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeTrue();
        var logged = rig.Log.At(LogLevel.Error).Count;

        Uninstall(registrar);
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        rig.Replicas.Publish();
        await registrar.RegisterLateAsync(CancellationToken.None).WaitAsync(HangGuard);

        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        rig.Types.PartsCalls.Should().ContainSingle("only the boot attempt described the type");
        rig.Blocks.Find(EchoId).Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().BeNull();
        rig.Log.At(LogLevel.Error).Should().HaveCount(logged);
    }

    [Fact]
    public async Task A_refusal_is_final_it_is_not_retried_and_the_boot_logs_it_once()
    {
        var owner = rig.Owner();
        var unregistered = PooledPartsRig.FixtureBlock(EchoId) with
        {
            BlockTypeId = "pool-fixture.unregistered",
            Inputs = [PooledPartsRig.FixtureBlock(EchoId).Inputs[0] with { Type = "Gadget" }],
        };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(unregistered));
        var registrar = rig.Registrar([owner]);

        await registrar.RegisterAtBootAsync(CancellationToken.None);

        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        rig.Log.At(LogLevel.Error).Should().ContainSingle();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Result.Should().Be(PartSwapResult.NotSwapped);
    }

    [Fact]
    public async Task A_block_refused_alone_for_a_shared_port_name_cuts_the_pool_sent_ids_and_names()
    {
        var owner = rig.Owner();
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var longText = new string('x', PoolCallLimits.MaxErrorMessageLength * 2);
        var port = "Port" + longText;
        var shared = echo with
        {
            BlockTypeId = "shared-" + longText,
            Inputs = [echo.Inputs[0] with { Name = port }],
            Outputs = [echo.Outputs[0] with { Name = port }],
        };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(echo, shared));
        var registrar = rig.Registrar([owner]);

        await registrar.RegisterAtBootAsync(CancellationToken.None);

        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().NotContain(longText);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Refused.Should().ContainSingle()
            .Which.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task A_flow_control_block_with_an_over_long_id_is_refused_alone_and_no_uncut_id_reaches_the_registry()
    {
        var owner = rig.Owner();
        var longText = new string('z', PoolCallLimits.MaxErrorMessageLength * 2);
        var suspending = PooledPartsRig.FixtureBlock(SuspendingId) with { BlockTypeId = "suspending-" + longText };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), suspending));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find(suspending.BlockTypeId).Should().BeNull();
        rig.BlockLogCapture.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Log.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Refused.Should().ContainSingle()
            .Which.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task A_block_with_a_missing_text_in_a_description_list_is_refused_alone_and_the_others_register()
    {
        var owner = rig.Owner();
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var gappy = echo with { BlockTypeId = "gappy", Inputs = [echo.Inputs[0] with { AllowedValues = ["a", null!] }] };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(echo, gappy));
        var registrar = rig.Registrar([owner]);

        await registrar.RegisterAtBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("gappy").Should().BeNull();
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("missing");
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["gappy"]));
    }

    [Fact]
    public async Task A_block_with_an_over_long_port_name_is_refused_alone_and_no_uncut_name_is_logged_or_stored()
    {
        var owner = rig.Owner();
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var longText = new string('p', PoolCallLimits.MaxErrorMessageLength * 2);
        var wide = echo with { BlockTypeId = "wide", Inputs = [echo.Inputs[0] with { Name = "In" + longText }] };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(echo, wide));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("wide").Should().BeNull();
        rig.BlockLogCapture.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Log.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["wide"]));
    }

    [Fact]
    public async Task A_block_refused_for_its_shape_cuts_the_pool_sent_text_in_the_log_and_the_stored_reason()
    {
        var owner = rig.Owner();
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var longText = new string('y', PoolCallLimits.MaxErrorMessageLength * 2);
        var broken = echo with
        {
            BlockTypeId = "broken-" + longText,
            Inputs = [echo.Inputs[0] with { Name = "Port" + longText, Type = "Gadget" + longText }],
        };
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(echo, broken));
        var registrar = rig.Registrar([owner]);

        await registrar.RegisterAtBootAsync(CancellationToken.None);

        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().NotContain(longText);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Reason.Should().NotContain(longText);
    }

    [Fact]
    public async Task A_pooled_owner_registers_its_trigger_types_from_the_description_and_asks_for_a_sync()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(TriggerParts(Trigger("pool-fixture.one"), Trigger("pool-fixture.two")));
        using var sync = rig.Reloader.SubscribeSyncRequests();

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeOfType<PooledTriggerFactory>().Which.Owner.Should().Be(owner);
        rig.TriggerTypes.Find("pool-fixture.two").Should().BeOfType<PooledTriggerFactory>();
        sync.TryTake().Should().BeTrue("the arms of the new types do not wait for the backstop");
        rig.Reloader.DrainTypeRestarts().Should().BeEquivalentTo("pool-fixture.one", "pool-fixture.two");
    }

    [Fact]
    public async Task A_refused_trigger_id_is_logged_and_the_owner_s_other_types_are_registered()
    {
        var owner = rig.Owner();
        var builtIn = new TakenTriggerFactory("pool-fixture.taken");
        rig.TriggerTypes.Register(builtIn);
        rig.Types.Parts = (_, _, _) => Task.FromResult(TriggerParts(Trigger("pool-fixture.taken"), Trigger("pool-fixture.free")));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.TriggerTypes.Find("pool-fixture.taken").Should().BeSameAs(builtIn);
        rig.TriggerTypes.Find("pool-fixture.free").Should().BeOfType<PooledTriggerFactory>();
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("pool-fixture.taken").And.Contain("without an owner");
        rig.Reloader.DrainTypeRestarts().Should().Equal("pool-fixture.free");
    }

    [Fact]
    public async Task A_refused_block_shape_withholds_the_blocks_and_still_registers_the_triggers()
    {
        var owner = rig.Owner();
        var unregistered = PooledPartsRig.FixtureBlock(EchoId) with
        {
            BlockTypeId = "pool-fixture.unregistered",
            Inputs = [PooledPartsRig.FixtureBlock(EchoId).Inputs[0] with { Type = "Gadget" }],
        };
        rig.Types.Parts = (_, _, _) => Task.FromResult(
            new PluginPartsDescriptor([PooledPartsRig.FixtureBlock(EchoId), unregistered], [Trigger("pool-fixture.one")], []));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Result.Should().Be(PartSwapResult.NotSwapped);
        rig.TriggerTypes.Find("pool-fixture.one").Should().BeOfType<PooledTriggerFactory>();
    }

    [Fact]
    public async Task An_update_restarts_the_described_trigger_ids_and_removes_the_ones_it_dropped()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar();
        rig.Types.Parts = (_, _, _) => Task.FromResult(TriggerParts(Trigger("pool-fixture.one"), Trigger("pool-fixture.two")));
        await CompleteAsync(registrar, owner);
        rig.Reloader.DrainTypeRestarts();
        using var sync = rig.Reloader.SubscribeSyncRequests();
        rig.Types.Parts = (_, _, _) => Task.FromResult(TriggerParts(Trigger("pool-fixture.two"), Trigger("pool-fixture.three")));

        await CompleteAsync(registrar, owner with { Version = "3.0.0" });

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        rig.TriggerTypes.Find("pool-fixture.two").Should().BeOfType<PooledTriggerFactory>();
        rig.TriggerTypes.Find("pool-fixture.three").Should().BeOfType<PooledTriggerFactory>();
        rig.Reloader.DrainTypeRestarts().Should().BeEquivalentTo("pool-fixture.two", "pool-fixture.three");
        sync.TryTake().Should().BeTrue();
    }

    [Fact]
    public async Task An_owner_registered_late_asks_for_a_sync_then()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner]);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        using var sync = rig.Reloader.SubscribeSyncRequests();
        await registrar.RegisterAtBootAsync(CancellationToken.None);
        sync.TryTake().Should().BeFalse("nothing was registered");
        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();

        rig.Types.Parts = (_, _, _) => Task.FromResult(TriggerParts(Trigger("pool-fixture.one")));
        rig.Replicas.Publish();
        await registrar.RegisterLateAsync(CancellationToken.None).WaitAsync(HangGuard);

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeOfType<PooledTriggerFactory>();
        sync.TryTake().Should().BeTrue();
        rig.Reloader.DrainTypeRestarts().Should().Equal("pool-fixture.one");
    }

    public static TheoryData<string> OwnerRefusals => new() { "selection", PluginCallCodes.FactoryFailed, PluginCallCodes.TypeNotFound, PluginCallCodes.HostTypeMissing };

    [Theory]
    [MemberData(nameof(OwnerRefusals))]
    public async Task A_refused_owner_loses_its_trigger_types_and_is_not_retried(string refusal)
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar();
        rig.Types.Parts = (_, _, _) => Task.FromResult(TriggerParts(Trigger("pool-fixture.one")));
        await CompleteAsync(registrar, owner);
        rig.Reloader.DrainTypeRestarts();
        using var sync = rig.Reloader.SubscribeSyncRequests();
        if (refusal == "selection")
        {
            rig.Paths.Select(owner.PluginTypeId, new PluginAssemblyPathSelection.Missing(false));
        }
        else
        {
            rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(new PooledPluginCallException(refusal, "the pool refused"));
        }

        await CompleteAsync(registrar, owner with { Version = "3.0.0" });

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        sync.TryTake().Should().BeTrue("the arms of the removed type stop at the next sync");
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        rig.Reloader.DrainTypeRestarts().Should().BeEmpty();
    }

    [Fact]
    public async Task A_describe_failure_keeps_the_owner_s_trigger_types_and_goes_late()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar();
        rig.Types.Parts = (_, _, _) => Task.FromResult(TriggerParts(Trigger("pool-fixture.one")));
        await CompleteAsync(registrar, owner);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());

        await CompleteAsync(registrar, owner with { Version = "3.0.0" });

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeOfType<PooledTriggerFactory>();
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeTrue();
    }

    [Fact]
    public async Task A_trigger_registration_is_written_only_while_its_owner_is_current()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner]);
        var answer = new TaskCompletionSource<PluginPartsDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fails = true;
        rig.Types.Parts = (_, _, _) => fails ? Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning()) : answer.Task;
        await registrar.RegisterAtBootAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);
        fails = false;
        rig.Replicas.Publish();
        var late = registrar.RegisterLateAsync(CancellationToken.None);
        await rig.Types.WaitForCallAsync(HangGuard);

        Uninstall(registrar);
        answer.SetResult(TriggerParts(Trigger("pool-fixture.one")));
        await late.WaitAsync(HangGuard);

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        rig.Reloader.DrainTypeRestarts().Should().BeEmpty();
    }

    private static TriggerTypeDescriptor Trigger(string triggerTypeId) => PooledTriggerFactoryTests.Descriptor(triggerTypeId);

    private static PluginPartsDescriptor TriggerParts(params TriggerTypeDescriptor[] triggers) => new([], triggers, []);

    private static async Task CompleteAsync(PooledPartsRegistrar registrar, PooledPartsOwner owner)
    {
        var prepared = await registrar.PrepareAsync(owner, owner.Version, BootOnlyPartKinds.None, CancellationToken.None);
        _ = prepared.Triggers?.Complete([], null, RegistryCommits.Immediate);
    }

    private sealed class TakenTriggerFactory(string id) : ITriggerPluginFactory
    {
        public string TriggerTypeId { get; } = id;

        public string DisplayName => TriggerTypeId;

        public string Description => string.Empty;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => throw new NotSupportedException();
    }

    private void Uninstall(PooledPartsRegistrar registrar)
    {
        rig.Release(rig.Types, new RecordingScopes(), registrar, new RecordingLog<PooledTypeRelease>())
            .Release(PooledPartsRig.FixtureTypeId);
        rig.Records.ForgetPartSwaps(PooledPartsRig.FixtureTypeId);
    }

    private static async Task<PluginPartsDescriptor> HangAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    private static async Task WhenNoLongerLateAsync(PooledPartsRegistrar registrar, string pluginTypeId)
    {
        while (registrar.IsLate(pluginTypeId))
        {
            await Task.Yield();
        }
    }

    private static async Task WhenHoldEndsAsync(PooledPartsRegistrar registrar)
    {
        while (registrar.IsHolding)
        {
            await Task.Yield();
        }
    }
}
