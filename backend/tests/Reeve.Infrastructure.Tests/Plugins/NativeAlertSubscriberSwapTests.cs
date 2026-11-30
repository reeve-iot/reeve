using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class NativeAlertSubscriberSwapTests
{
    private const string TypeId = "com.example.notify";
    private const string Target = "2.0.0";
    private const string Booted = "1.0.0";
    private const string SwapBlock = "com.example.notify.send";

    private readonly NativeBootLedger _ledger = new();
    private readonly PluginRuntimeRecords _records = TestPluginRuntimeRecords.Create();
    private readonly FakeAlertSubscriberSlots _slots = new();
    private readonly WorkflowBlockRegistry _blocks = new([], []);

    [Fact]
    public async Task A_plugin_with_blocks_and_an_alert_subscriber_that_both_swap_needs_no_restart()
    {
        var registration = Prepared(BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers, withBlocks: true);
        registration.PendingBootOnlyPartKinds.Should().HaveFlag(BootOnlyPartKinds.AlertSubscribers);

        var completed = await registration.AfterInstanceCallsAsync([Reload(new CallResult.Ok(Target))], RegistryCommits.Immediate);

        completed.AlertSubscribersOutcome.Should().Be(AlertSubscriberSwapOutcome.Live(Target));
        completed.BlocksOutcome!.Swapped.Should().BeTrue();
        completed.BootOnlyPartsPending.Should().BeFalse();
        _slots.Replacements.Should().ContainSingle().Which.Types.Should().ContainSingle()
            .Which.Type.Should().Be(typeof(NotifySubscriber));
        _records.Read(TypeId).AlertSubscribers.Should().Be(AlertSubscriberSwapOutcome.Live(Target));
    }

    [Fact]
    public async Task A_subscriber_that_cannot_be_built_keeps_the_kind_pending_and_names_the_reason()
    {
        var registration = Prepared(BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers, withBlocks: true);
        _slots.Answer = new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Failed, "`NotifySubscriber` could not be built: boom");

        var completed = await registration.AfterInstanceCallsAsync([Reload(new CallResult.Ok(Target))], RegistryCommits.Immediate);

        completed.AlertSubscribersOutcome!.Describe().Should().StartWith("alert subscribers after restart:").And.Contain("boom");
        completed.BootOnlyPartsPending.Should().BeTrue();
        completed.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.AlertSubscribers, "the blocks swapped, so only the subscribers wait for a restart");
        _records.Read(TypeId).AlertSubscribers!.Result.Should().Be(PartSwapResult.AfterRestart);
    }

    [Theory]
    [MemberData(nameof(InstanceCallsThatStopTheSwap))]
    public async Task An_instance_call_that_did_not_succeed_swaps_no_subscriber(CallResult result)
    {
        var registration = Prepared(BootOnlyPartKinds.AlertSubscribers, withBlocks: false);

        var completed = await registration.AfterInstanceCallsAsync([Reload(result)], RegistryCommits.Immediate);

        _slots.Replacements.Should().BeEmpty();
        completed.AlertSubscribersOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        completed.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.AlertSubscribers);
    }

    public static TheoryData<CallResult> InstanceCallsThatStopTheSwap => new()
    {
        new CallResult.Failed("the reload threw", Target),
        new CallResult.Cancelled(),
        new CallResult.Ok(Booted),
    };

    [Fact]
    public async Task A_host_failure_of_the_activation_swaps_no_subscriber()
    {
        var registration = Prepared(BootOnlyPartKinds.AlertSubscribers, withBlocks: false);

        var completed = await registration.AfterInstanceCallsAsync(
            [], RegistryCommits.Immediate, hostFailure: "the enabled instances could not be read: db down");

        _slots.Replacements.Should().BeEmpty();
        completed.AlertSubscribersOutcome!.Reason.Should().Contain("enabled instances could not be read");
    }

    [Fact]
    public async Task A_superseded_commit_swaps_nothing_and_records_no_outcome()
    {
        var registration = Prepared(BootOnlyPartKinds.AlertSubscribers, withBlocks: false);

        var completed = await registration.AfterInstanceCallsAsync([], _ => false);

        completed.AlertSubscribersOutcome.Should().BeNull();
        _records.Read(TypeId).AlertSubscribers.Should().BeNull();
        _ledger.BootOnlyPartsOf(TypeId)!.TryGetVersion(BootOnlyPartKinds.AlertSubscribers, out var version).Should().BeTrue();
        version.Should().Be(Booted);
    }

    [Fact]
    public async Task A_version_that_drops_every_subscriber_withdraws_them_and_leaves_nothing_behind()
    {
        _ledger.RecordBootOnlyParts(TypeId, BootOnlyPartKinds.AlertSubscribers, Booted);
        _slots.Holding.Add(TypeId);
        var swap = NativeAlertSubscriberSwap.Prepare(
            TypeId, Target, new PluginLoader.NativeFactoryLoadResult(null, null), _slots, _ledger, _records, NullLogger.Instance);
        var registration = new NativeRegisterOutcome(true, TypeId, null) { Result = new CallResult.Ok(Target), AlertSubscribers = swap };

        var completed = await registration.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        _slots.Replacements.Should().ContainSingle().Which.Types.Should().BeEmpty();
        completed.BootOnlyPartsPending.Should().BeFalse();
        BootOnlyPartsFunction.Decide(BootOnlyPartKinds.None, _ledger.BootOnlyPartsOf(TypeId), "3.0.0").Pending
            .Should().BeFalse("a later version without subscribers finds no subscriber loaded at an older one");
    }

    [Fact]
    public async Task An_instanceless_plugin_whose_subscribers_swap_counts_as_registered_at_the_target()
    {
        var registration = Prepared(BootOnlyPartKinds.AlertSubscribers, withBlocks: false) with
        {
            Instanceless = true,
            Result = new CallResult.NotApplicable(),
        };

        var completed = await registration.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        ActivationOutcome.Ran(Target, [completed.Call], hostFailure: null, stopping: false).Verdict
            .Should().Be(ActivationVerdict.Succeeded);
    }

    [Fact]
    public void A_plugin_that_never_had_a_subscriber_prepares_no_swap()
    {
        NativeAlertSubscriberSwap.Prepare(
                TypeId, Target, new PluginLoader.NativeFactoryLoadResult(null, null), _slots, _ledger, _records, NullLogger.Instance)
            .Should().BeNull();
    }

    private NativeRegisterOutcome Prepared(BootOnlyPartKinds declared, bool withBlocks)
    {
        _ledger.RecordBootOnlyParts(TypeId, declared, Booted);
        var load = new PluginLoader.NativeFactoryLoadResult(null, null)
        {
            BootOnlyParts = declared,
            AlertSubscribers = [new PluginAlertSubscriberType(typeof(NotifySubscriber), TypeId, PluginManifestPermissions.Empty)],
        };
        NativeBlockSwap? blocks = null;
        if (withBlocks)
        {
            _blocks.ReplaceOwnedBlocks(TypeId, [TestBlockFactory.Int(SwapBlock, "Count")]);
            blocks = new NativeBlockSwap(
                TypeId, Target, [TestBlockFactory.Int(SwapBlock, "Count")], declared, _blocks, _ledger, _records, NullLogger.Instance);
        }

        var verdict = BootOnlyPartsFunction.Decide(declared, _ledger.BootOnlyPartsOf(TypeId), Target);
        return new NativeRegisterOutcome(true, TypeId, null)
        {
            Result = new CallResult.Ok(Target),
            BootOnlyPartsPending = verdict.Pending,
            PendingBootOnlyPartKinds = verdict.NamedKinds,
            Blocks = blocks,
            AlertSubscribers = NativeAlertSubscriberSwap.Prepare(TypeId, Target, load, _slots, _ledger, _records, NullLogger.Instance),
        };
    }

    private static ActivationCall Reload(CallResult result) =>
        new(CallKind.Reload, new FaultSubject.Instance(Guid.NewGuid()), result);

    private sealed class NotifySubscriber : ISystemAlertSubscriber
    {
        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
    }
}
