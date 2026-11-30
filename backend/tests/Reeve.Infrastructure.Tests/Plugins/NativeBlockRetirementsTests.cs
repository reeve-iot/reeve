using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.Tests.Shared.TestBlockRetirements;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class NativeBlockRetirementsTests
{
    private const string Plugin = "acme.notify";
    private const string Block = "acme.notify.send";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly SignallingTimeProvider _time = new();

    [Fact]
    public async Task Blocks_no_live_run_uses_are_removed_and_their_refusal_ends()
    {
        var registry = RegistryOwning(Plugin, Block);
        var records = TestPluginRuntimeRecords.Create();
        var ledger = new NativeBootLedger();
        ledger.RecordPartsLoaded(Plugin, BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers, "1.0.0");
        var retirements = Create(registry, records, new ScriptedLiveRuns([]), _time, ledger);

        var outcome = await retirements.Begin(Plugin)!.WaitAsync(Guard);

        outcome.Result.Should().Be(BlockRetirementResult.Removed);
        registry.Find(Block).Should().BeNull("no run uses the block, so the uninstall removes it at once");
        retirements.RetiringOwnerOf(Block).Should().BeNull("nothing is left to refuse once the blocks are gone");
        ledger.BootOnlyPartsOf(Plugin)!.Loaded.Should().Be(BootOnlyPartKinds.AlertSubscribers,
            "the blocks no longer count against the type's restart verdict, its other kinds still do");
        records.Read(Plugin).Retirement.Should().Be(BlockRetirementOutcome.Removed);
        records.Read(Plugin).Retirement!.BlockTypeIds.Should().BeEquivalentTo([Block],
            "the plugin view still finds the runs a peer's kept blocks serve after this replica removed its own");
    }

    [Fact]
    public async Task Starts_are_refused_from_the_moment_the_retirement_begins()
    {
        var liveRuns = new ScriptedLiveRuns([]) { Gate = new TaskCompletionSource() };
        var retirements = Create(RegistryOwning(Plugin, Block), TestPluginRuntimeRecords.Create(), liveRuns, _time);

        var settled = retirements.Begin(Plugin)!;

        retirements.RetiringOwnerOf(Block).Should().Be(Plugin, "the refusal must not wait for the live runs to be read");
        liveRuns.Gate.SetResult();
        await settled.WaitAsync(Guard);
    }

    [Fact]
    public async Task Runs_still_going_after_the_wait_are_reported_and_the_blocks_and_the_refusal_stay()
    {
        var registry = RegistryOwning(Plugin, Block);
        var records = TestPluginRuntimeRecords.Create();
        var running = Run("Morning");
        var retirements = Create(registry, records, new ScriptedLiveRuns([running]), _time);

        var settled = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);
        _time.Advance(retirements.WaitBudget);
        var outcome = await settled.WaitAsync(Guard);

        outcome.Result.Should().Be(BlockRetirementResult.Kept);
        outcome.Runs.Should().Equal([running], "the operator is told which runs still use the blocks");
        registry.Find(Block).Should().NotBeNull("a live run still needs the block until the restart");
        retirements.RetiringOwnerOf(Block).Should().Be(Plugin, "starts stay refused until the restart");
        records.Read(Plugin).Retirement.Should().Be(outcome);
        records.Read(Plugin).Retirement!.BlockTypeIds.Should().BeEquivalentTo([Block]);
    }

    [Fact]
    public async Task A_run_that_ends_during_the_wait_lets_the_blocks_go()
    {
        var registry = RegistryOwning(Plugin, Block);
        var retirements = Create(registry, TestPluginRuntimeRecords.Create(), new ScriptedLiveRuns([Run("Morning")], []), _time);

        var settled = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);
        _time.Advance(NativeBlockRetirements.PollInterval);
        var outcome = await settled.WaitAsync(Guard);

        outcome.Result.Should().Be(BlockRetirementResult.Removed);
        registry.Find(Block).Should().BeNull();
    }

    [Fact]
    public async Task Live_runs_that_cannot_be_read_keep_the_blocks_when_the_wait_ends()
    {
        var registry = RegistryOwning(Plugin, Block);
        var liveRuns = new ScriptedLiveRuns([]) { Fault = new InvalidOperationException("database down") };
        var retirements = Create(registry, TestPluginRuntimeRecords.Create(), liveRuns, _time);

        var settled = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);
        _time.Advance(retirements.WaitBudget);
        var outcome = await settled.WaitAsync(Guard);

        outcome.Result.Should().Be(BlockRetirementResult.Kept);
        outcome.Reason.Should().NotBeNull("an unread count is not zero, and the answer says why the blocks stayed");
        registry.Find(Block).Should().NotBeNull();
    }

    [Fact]
    public async Task A_reinstall_after_the_wait_ends_the_refusal_and_leaves_the_blocks_to_its_activation()
    {
        var registry = RegistryOwning(Plugin, Block);
        var records = TestPluginRuntimeRecords.Create();
        var retirements = Create(registry, records, new ScriptedLiveRuns([Run("Morning")]), _time);
        var settled = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);
        _time.Advance(retirements.WaitBudget);
        await settled.WaitAsync(Guard);

        retirements.End(Plugin);

        retirements.RetiringOwnerOf(Block).Should().BeNull("the type is installed again, so its workflows may start");
        retirements.AnyRetiring.Should().BeFalse();
        registry.Find(Block).Should().NotBeNull("the install's own activation decides about the blocks");
        records.Read(Plugin).Retirement.Should().BeNull("the uninstall's outcome no longer describes the type");
    }

    [Fact]
    public async Task A_reinstall_during_the_wait_stops_it_without_removing_the_blocks()
    {
        var registry = RegistryOwning(Plugin, Block);
        var retirements = Create(registry, TestPluginRuntimeRecords.Create(), new ScriptedLiveRuns([Run("Morning")], []), _time);
        var settled = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);

        retirements.End(Plugin);
        var outcome = await settled.WaitAsync(Guard);

        outcome.Result.Should().Be(BlockRetirementResult.Ended);
        registry.Find(Block).Should().NotBeNull();
        retirements.RetiringOwnerOf(Block).Should().BeNull();
    }

    [Fact]
    public async Task The_removal_waits_for_the_type_s_activation_gate()
    {
        var registry = RegistryOwning(Plugin, Block);
        var gate = new PluginTypeActivationGate();
        var retirements = Create(registry, TestPluginRuntimeRecords.Create(), new ScriptedLiveRuns([]), _time, gate: gate);

        Task<BlockRetirementOutcome> settled;
        using (await gate.EnterAsync(Plugin, CancellationToken.None))
        {
            settled = retirements.Begin(Plugin)!;
            await Spin.UntilAsync(() => gate.EntrantsFor(Plugin) == 2 || settled.IsCompleted,
                because: "the zero reading leads the removal to the type's gate");
            settled.IsCompleted.Should().BeFalse("an activation of the type holds its gate");
            registry.Find(Block).Should().NotBeNull();
        }

        (await settled.WaitAsync(Guard)).Result.Should().Be(BlockRetirementResult.Removed);
        registry.Find(Block).Should().BeNull();
    }

    [Fact]
    public async Task A_second_uninstall_during_the_wait_answers_the_same_outcome_as_the_first()
    {
        var running = Run("Morning");
        var retirements = Create(RegistryOwning(Plugin, Block), TestPluginRuntimeRecords.Create(), new ScriptedLiveRuns([running]), _time);
        var first = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);

        var second = retirements.Begin(Plugin)!;
        _time.Advance(retirements.WaitBudget);

        var outcomes = await Task.WhenAll(first, second).WaitAsync(Guard);
        outcomes.Should().NotBeEmpty().And.AllSatisfy(outcome =>
        {
            outcome.Result.Should().Be(BlockRetirementResult.Kept, "the type was not installed again, so no answer may say it was");
            outcome.Runs.Should().Equal([running]);
        });
    }

    [Fact]
    public async Task A_reinstall_that_lands_on_the_deadline_answers_that_the_retirement_ended()
    {
        var records = TestPluginRuntimeRecords.Create();
        var retirements = Create(RegistryOwning(Plugin, Block), records, new ScriptedLiveRuns([Run("Morning")]), _time);
        var settled = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);
        var deadlineReached = false;
        records.Changed += _ =>
        {
            if (deadlineReached)
                return;
            deadlineReached = true;
            _time.Advance(retirements.WaitBudget);
        };

        retirements.End(Plugin);
        var outcome = await settled.WaitAsync(Guard);

        outcome.Result.Should().Be(BlockRetirementResult.Ended, "the reinstall ended the wait before its reading could keep the blocks");
        records.Read(Plugin).Retirement.Should().BeNull("the type is installed again");
    }

    [Fact]
    public async Task A_reinstall_after_the_blocks_were_removed_forgets_the_removal()
    {
        var records = TestPluginRuntimeRecords.Create();
        var retirements = Create(RegistryOwning(Plugin, Block), records, new ScriptedLiveRuns([]), _time);
        (await retirements.Begin(Plugin)!.WaitAsync(Guard)).Result.Should().Be(BlockRetirementResult.Removed);

        retirements.End(Plugin);

        records.Read(Plugin).Retirement.Should().BeNull("the uninstall's outcome no longer describes an installed type");
    }

    [Fact]
    public async Task A_shorter_action_time_budget_shortens_the_wait()
    {
        var actionTimeBudget = TimeSpan.FromSeconds(12);
        var retirements = Create(RegistryOwning(Plugin, Block), TestPluginRuntimeRecords.Create(), new ScriptedLiveRuns([Run("Morning")]), _time,
            actionTimeBudget: actionTimeBudget);
        var settled = retirements.Begin(Plugin)!;
        await _time.TimerCreated.WaitAsync(Guard);

        _time.Advance(actionTimeBudget);

        (await settled.WaitAsync(Guard)).Result.Should().Be(BlockRetirementResult.Kept,
            "the uninstall request is a writing handler, which is declared to end within the action time budget");
    }

    [Fact]
    public void A_type_without_native_blocks_has_nothing_to_retire()
    {
        var retirements = Create(RegistryOwning("other.plugin", "other.block"), TestPluginRuntimeRecords.Create(), new ScriptedLiveRuns([]), _time);

        retirements.Begin(Plugin).Should().BeNull();
        retirements.AnyRetiring.Should().BeFalse();
    }

    private sealed class SignallingTimeProvider : FakeTimeProvider
    {
        public SemaphoreSlim TimerCreated { get; } = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            TimerCreated.Release();
            return timer;
        }
    }
}
