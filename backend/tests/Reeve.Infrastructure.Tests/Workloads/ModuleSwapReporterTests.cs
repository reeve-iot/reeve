using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Versioning;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;
using Reeve.Tests.Shared.Fakes;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class ModuleSwapReporterTests : IDisposable
{
    private const string ReplicaId = "replica-A";
    private const string TypeId = "zwave";
    private const string Other = "hue";
    private const string V = "2.0.0";
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);
    private static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    private readonly ReplicaProcessIdentity _process;

    private readonly FakeClusterBus _bus = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private readonly FakeTargetableTypes _targetable = new();
    private readonly PluginRuntimeRecords _records;

    public ModuleSwapReporterTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(ReplicaId);
        _process = new ReplicaProcessIdentity(identity);
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        _records = new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(false, null), identity, _process,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private Guid Incarnation => _process.Local.ProcessId;

    public void Dispose() => _stopping.Dispose();

    [Fact]
    public async Task The_first_publish_at_boot_s_end_covers_every_targetable_type_and_only_those()
    {
        Targetable(TypeId, Other);
        var reporter = NewReporter();
        _records.MarkBootFinished();

        await reporter.AnnounceAllLoadedAsync();

        Acks().Select(a => a.ModuleId).Should().BeEquivalentTo([TypeId, Other]);
    }

    [Fact]
    public async Task Nothing_is_published_before_boot_has_finished()
    {
        Targetable(TypeId);
        var reporter = NewReporter();

        await reporter.AnnounceAllLoadedAsync();
        await reporter.PublishNowAsync(TypeId);
        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Running);
        _time.Advance(Window);

        Acks().Should().BeEmpty();
    }

    [Fact]
    public async Task Changes_within_one_window_are_one_publish()
    {
        var reporter = await BootedAsync(TypeId);

        _records.SetStarting(Guid.NewGuid(), TypeId);
        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Running);
        _records.RecordOccurrence(TypeId, new FaultSubject.Registration(TypeId), V, "boom");
        _time.Advance(Window - TimeSpan.FromMilliseconds(1));
        Acks().Should().BeEmpty("the window has not closed yet");

        _time.Advance(TimeSpan.FromMilliseconds(1));

        await Eventually(() => Acks().Count == 1);
        Acks().Should().ContainSingle().Which.ModuleId.Should().Be(TypeId);
        GC.KeepAlive(reporter);
    }

    [Fact]
    public async Task A_change_after_a_window_closed_opens_another()
    {
        var reporter = await BootedAsync(TypeId);
        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Running);
        _time.Advance(Window);
        await Eventually(() => Acks().Count == 1);

        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Faulted);
        _time.Advance(Window);

        await Eventually(() => Acks().Count == 2);
        GC.KeepAlive(reporter);
    }

    [Fact]
    public async Task A_window_publishes_only_the_types_changed_within_it()
    {
        var reporter = await BootedAsync(TypeId, Other);
        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Running);
        _time.Advance(Window);
        await Eventually(() => Acks().Count == 1);

        _records.SetFinal(Guid.NewGuid(), Other, V, InstanceStatus.Running);
        _time.Advance(Window);

        await Eventually(() => Acks().Count >= 2);
        Acks().Select(a => a.ModuleId).Should().Equal(TypeId, Other);
        GC.KeepAlive(reporter);
    }

    [Fact]
    public async Task A_nudge_republishes_every_targetable_type()
    {
        var reporter = await BootedAsync(TypeId, Other);

        await reporter.OnBusMessageAsync(Nudge(), CancellationToken.None);

        Acks().Select(a => a.ModuleId).Should().BeEquivalentTo([TypeId, Other]);
    }

    [Fact]
    public async Task A_peer_s_report_is_not_acted_on()
    {
        var reporter = await BootedAsync(TypeId);

        await reporter.OnBusMessageAsync(new ModuleSwapAck("replica-B", TypeId, V, Now), CancellationToken.None);

        Acks().Should().BeEmpty();
    }

    [Fact]
    public async Task Publish_now_publishes_with_no_change()
    {
        var reporter = await BootedAsync(TypeId);

        await reporter.PublishNowAsync(TypeId);

        Acks().Should().ContainSingle().Which.ModuleId.Should().Be(TypeId);
    }

    [Fact]
    public async Task Nothing_is_published_after_stopping()
    {
        var reporter = await BootedAsync(TypeId);
        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Running);

        _stopping.Cancel();
        _time.Advance(Window);
        await reporter.PublishNowAsync(TypeId);
        await reporter.AnnounceAllLoadedAsync();

        Acks().Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_that_is_not_targetable_is_never_published()
    {
        var reporter = await BootedAsync(TypeId);

        _records.SetFinal(Guid.NewGuid(), "platform-type", V, InstanceStatus.Running);
        _time.Advance(Window);
        await reporter.PublishNowAsync("platform-type");

        Acks().Should().BeEmpty();
    }

    [Fact]
    public async Task A_lane_that_may_change_the_targetable_set_re_reads_it_and_publishes_a_newly_targetable_type()
    {
        var reporter = await BootedAsync(TypeId);
        Targetable(Other);

        _records.NoteTargetableMayHaveChanged();
        _time.Advance(Window);

        await Eventually(() => Acks().Count == 1);
        Acks().Single().ModuleId.Should().Be(Other);
        _records.IsTargetable(Other).Should().BeTrue();
        GC.KeepAlive(reporter);
    }

    [Fact]
    public async Task A_type_that_is_no_longer_targetable_stops_being_published()
    {
        var reporter = await BootedAsync(TypeId);
        _targetable.Remove(TypeId);

        _records.NoteTargetableMayHaveChanged();
        _time.Advance(Window);
        await reporter.PublishNowAsync(TypeId);

        Acks().Should().BeEmpty();
        _records.IsTargetable(TypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_targetable_read_keeps_the_set_it_had()
    {
        var reporter = await BootedAsync(TypeId);
        Unreadable(true);

        await reporter.AnnounceAllLoadedAsync();

        Acks().Should().ContainSingle().Which.ModuleId.Should().Be(TypeId);
    }

    [Fact]
    public async Task A_boot_whose_first_read_fails_retries_after_the_window_and_then_publishes()
    {
        Targetable(TypeId);
        var reporter = NewReporter();
        _records.MarkBootFinished();
        Unreadable(true);

        await reporter.AnnounceAllLoadedAsync();
        Acks().Should().BeEmpty();
        _records.IsTargetableKnown.Should().BeFalse();

        Unreadable(false);
        _time.Advance(Window);

        await Eventually(() => Acks().Any(a => a.ModuleId == TypeId));
        _records.IsTargetableKnown.Should().BeTrue();
    }

    [Fact]
    public async Task Each_further_failed_read_waits_twice_as_long_as_the_last()
    {
        Targetable(TypeId);
        var reporter = NewReporter();
        _records.MarkBootFinished();
        Unreadable(true);

        await reporter.AnnounceAllLoadedAsync();
        _time.Advance(Window);
        await Eventually(() => _targetable.Reads == 2);

        _time.Advance(Window);
        _targetable.Reads.Should().Be(2, "the second retry waits two windows");

        _time.Advance(Window);
        await Eventually(() => _targetable.Reads == 3);
    }

    [Fact]
    public async Task A_read_that_fails_after_disposal_retries_nothing()
    {
        Targetable(TypeId);
        var reporter = NewReporter();
        _records.MarkBootFinished();
        Unreadable(true);
        reporter.Dispose();

        await reporter.AnnounceAllLoadedAsync();
        _time.Advance(Window * 4);

        _targetable.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_retry_armed_before_disposal_never_reads()
    {
        Targetable(TypeId);
        var reporter = NewReporter();
        _records.MarkBootFinished();
        Unreadable(true);
        await reporter.AnnounceAllLoadedAsync();

        reporter.Dispose();
        _time.Advance(Window * 4);

        _targetable.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_retry_already_queued_at_disposal_never_reads()
    {
        Targetable(TypeId);
        var time = new QueuedCallbacks();
        var reporter = NewReporter(time);
        _records.MarkBootFinished();
        Unreadable(true);
        await reporter.AnnounceAllLoadedAsync();

        reporter.Dispose();
        time.RunAll();

        time.Count.Should().Be(1, "the failed read armed its retry");
        _targetable.Reads.Should().Be(1);
    }

    private sealed class QueuedCallbacks : TimeProvider
    {
        private readonly List<(TimerCallback Callback, object? State)> _queued = [];

        public int Count => _queued.Count;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _queued.Add((callback, state));
            return new Inert();
        }

        public void RunAll()
        {
            foreach (var (callback, state) in _queued.ToList())
            {
                callback(state);
            }
        }

        private sealed class Inert : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_successful_read_cancels_the_retry_and_a_later_change_publishes_one_window_after()
    {
        Targetable(TypeId);
        var reporter = NewReporter();
        _records.MarkBootFinished();
        Unreadable(true);
        await reporter.AnnounceAllLoadedAsync();
        _time.Advance(Window);
        await Eventually(() => _targetable.Reads == 2);

        Unreadable(false);
        await reporter.AnnounceAllLoadedAsync();
        var acks = Acks().Count;
        var reads = _targetable.Reads;
        Register(TypeId, V);
        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Running);
        _time.Advance(Window);

        await Eventually(() => Acks().Count > acks);
        _time.Advance(Window * 64);
        _targetable.Reads.Should().Be(reads, "the retry was disposed when a read succeeded");
    }

    [Fact]
    public async Task The_retry_waits_no_longer_than_64_windows()
    {
        Targetable(TypeId);
        var reporter = NewReporter();
        _records.MarkBootFinished();
        Unreadable(true);
        await reporter.AnnounceAllLoadedAsync();

        for (var failures = 1; failures <= 8; failures++)
        {
            var delay = 1 << Math.Min(failures - 1, 6);
            var reads = _targetable.Reads;
            _time.Advance(Window * (delay - 1));
            _targetable.Reads.Should().Be(reads, $"retry {failures} waits {delay} windows");
            _time.Advance(Window);
            await Eventually(() => _targetable.Reads == reads + 1);
        }
    }

    [Fact]
    public async Task A_publish_carries_the_state_the_safe_mode_the_incarnation_and_a_growing_sequence()
    {
        var reporter = await BootedAsync(TypeId);
        Register(TypeId, V);
        _records.SetFinal(Guid.NewGuid(), TypeId, V, InstanceStatus.Running);

        await reporter.PublishNowAsync(TypeId);
        await reporter.PublishNowAsync(TypeId);

        var (first, second) = (Acks()[0], Acks()[1]);
        first.ReplicaId.Should().Be(ReplicaId);
        first.LoadedVersion.Should().Be(V);
        first.State.Should().Be("loadedAt");
        first.SafeMode.Should().Be("off");
        first.Incarnation.Should().Be(Incarnation);
        second.Sequence.Should().BeGreaterThan(first.Sequence!.Value);
    }

    [Fact]
    public async Task A_publish_carries_the_type_s_occurrences_and_survives_the_wire()
    {
        var reporter = await BootedAsync(TypeId);
        var instanceId = Guid.NewGuid();
        _records.RecordOccurrence(TypeId, new FaultSubject.Registration(TypeId), V, "kind changed");
        _records.RecordOccurrence(TypeId, new FaultSubject.Instance(instanceId), null, "start threw");

        await reporter.PublishNowAsync(TypeId);

        var ack = JsonSerializer.Deserialize<ModuleSwapAck>(JsonSerializer.Serialize(Acks().Single()))!;
        var report = ack.ToReport()!;
        report.Should().NotBeNull();
        report.Incarnation.Should().Be(Incarnation);
        report.State.Should().Be(ReplicaTypeState.NotRegistered);
        report.Version.Should().BeNull("the sentinel is not a version");
        report.Occurrences.Select(o => (o.Key.Subject, o.Key.Version, o.LatestReason)).Should().Equal(
            ((FaultSubject)new FaultSubject.Registration(TypeId), (string?)V, "kind changed"),
            (new FaultSubject.Instance(instanceId), null, "start threw"));
        ack.Occurrences!.Select(o => o.InstanceId).Should().Equal(null, instanceId);
    }

    [Fact]
    public async Task A_recorded_block_outcome_is_published_without_a_roll_and_survives_the_wire()
    {
        var reporter = await BootedAsync(TypeId);
        var outcome = BlockSwapOutcome.Live(V, ["foreign.block"]);

        _records.RecordBlocks(TypeId, outcome);
        _time.Advance(Window);
        await Eventually(() => Acks().Count == 1);

        var wire = JsonSerializer.Serialize(Acks().Single(), RedisClusterBus.JsonOptions);
        var blocks = JsonSerializer.Deserialize<ModuleSwapAck>(wire, RedisClusterBus.JsonOptions)!.ToReport()!.Blocks!;
        blocks.Should().Match<BlockSwapOutcome>(b => b.Result == PartSwapResult.Swapped && b.Version == V);
        blocks.Refused.Should().Equal("foreign.block");
        blocks.Describe().Should().Be(outcome.Describe());
        GC.KeepAlive(reporter);
    }

    [Theory]
    [MemberData(nameof(BlockOutcomesThatFellBack))]
    public void A_block_outcome_that_fell_back_keeps_its_result_and_reason_on_the_wire(BlockSwapOutcome outcome)
    {
        var ack = ReportingAck() with { Blocks = ModuleSwapBlocks.Of(outcome) };
        var wire = JsonSerializer.Serialize(ack, RedisClusterBus.JsonOptions);

        JsonSerializer.Deserialize<ModuleSwapAck>(wire, RedisClusterBus.JsonOptions)!.ToReport()!.Blocks.Should().Be(outcome);
    }

    public static TheoryData<BlockSwapOutcome> BlockOutcomesThatFellBack => new()
    {
        new BlockSwapOutcome(V, PartSwapResult.AfterRestart, "block `zwave.set` changed shape"),
        BlockSwapOutcome.NotSwapped(V, "the reload of instance x did not succeed"),
    };

    [Fact]
    public void An_ack_of_an_older_build_or_with_an_unknown_block_result_reports_no_block_outcome()
    {
        ReportingAck().ToReport()!.Blocks.Should().BeNull();

        var report = (ReportingAck() with { Blocks = new ModuleSwapBlocks(V, "swappedLater", null, null) }).ToReport();

        report.Should().NotBeNull("the rest of the report still reads");
        report!.Blocks.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(AlertSubscriberOutcomes))]
    public async Task A_recorded_alert_subscriber_outcome_is_published_and_survives_the_wire(AlertSubscriberSwapOutcome outcome)
    {
        var reporter = await BootedAsync(TypeId);

        _records.RecordAlertSubscribers(TypeId, outcome);
        _time.Advance(Window);
        await Eventually(() => Acks().Count == 1);

        var wire = JsonSerializer.Serialize(Acks().Single(), RedisClusterBus.JsonOptions);
        JsonSerializer.Deserialize<ModuleSwapAck>(wire, RedisClusterBus.JsonOptions)!.ToReport()!.AlertSubscribers
            .Should().Be(outcome);
        ReportingAck().ToReport()!.AlertSubscribers.Should().BeNull("a build that does not report alert subscribers sends no outcome");
        GC.KeepAlive(reporter);
    }

    public static TheoryData<AlertSubscriberSwapOutcome> AlertSubscriberOutcomes => new()
    {
        AlertSubscriberSwapOutcome.Live(V),
        AlertSubscriberSwapOutcome.AfterRestart(V, "`Ntfy` could not be built: boom"),
        AlertSubscriberSwapOutcome.NotSwapped(V, "the reload of instance x did not succeed"),
    };

    [Fact]
    public async Task An_uninstalled_type_s_block_retirement_is_published_although_it_is_not_targetable_and_survives_the_wire()
    {
        var reporter = await BootedAsync(TypeId);
        var runs = new[] { new Reeve.Application.Workflows.LiveBlockRun(Guid.NewGuid(), Guid.NewGuid(), "Morning", Reeve.Application.Workflows.WorkflowExecutionStateStatus.Running) };

        _records.RecordRetirement("gone-type", BlockRetirementOutcome.Kept(runs) with { BlockTypeIds = ["gone-type.send"] });
        _time.Advance(Window);
        await Eventually(() => Acks().Count == 1);

        var wire = JsonSerializer.Serialize(Acks().Single(), RedisClusterBus.JsonOptions);
        var report = JsonSerializer.Deserialize<ModuleSwapAck>(wire, RedisClusterBus.JsonOptions)!.ToReport()!;
        report.PluginTypeId.Should().Be("gone-type");
        report.Retirement.Should().BeEquivalentTo(new BlockRetirementReport(BlockRetirementResult.Kept, 1, null) { BlockTypeIds = ["gone-type.send"] },
            "a peer's view of the plugin's runs needs the block ids this replica kept");
        GC.KeepAlive(reporter);
    }

    [Fact]
    public async Task A_blocks_only_type_s_swap_outcome_is_published_and_a_nudge_republishes_it()
    {
        var reporter = await BootedAsync(TypeId);
        _records.RecordBlocks("blocks-only", BlockSwapOutcome.Live(V));
        _time.Advance(Window);
        await Eventually(() => Acks().Count == 1);
        _bus.Published.Clear();

        await reporter.OnBusMessageAsync(Nudge(), CancellationToken.None);

        Acks().Select(a => a.ModuleId).Should().BeEquivalentTo([TypeId, "blocks-only"]);
        Acks().Single(a => a.ModuleId == "blocks-only").ToReport()!.Blocks!.Result.Should().Be(PartSwapResult.Swapped);
    }

    [Fact]
    public async Task A_forgotten_outcome_of_a_type_that_is_not_targetable_is_published_cleared_once_and_then_no_more()
    {
        var reporter = await BootedAsync(TypeId);
        _records.RecordRetirement("gone-type", BlockRetirementOutcome.Removed);
        await reporter.PublishNowAsync("gone-type");

        _records.ForgetRetirement("gone-type");
        await reporter.PublishNowAsync("gone-type");
        await reporter.PublishNowAsync("gone-type");

        Acks().Select(a => a.ToReport()!.Retirement?.Result).Should().Equal(BlockRetirementResult.Removed, null);
        GC.KeepAlive(reporter);
    }

    [Fact]
    public void An_ack_of_an_older_build_or_with_an_unknown_retirement_result_reports_no_retirement()
    {
        ReportingAck().ToReport()!.Retirement.Should().BeNull();

        var report = (ReportingAck() with { Retirement = new ModuleSwapRetirement("retiredLater", 2, null) }).ToReport();

        report.Should().NotBeNull("the rest of the report still reads");
        report!.Retirement.Should().BeNull();
    }

    private ModuleSwapAck ReportingAck() =>
        new("replica-B", TypeId, V, Now) { State = "loadedAt", SafeMode = "off", Incarnation = Incarnation, Sequence = 1 };

    [Fact]
    public void A_peer_report_with_the_restart_state_is_read()
    {
        var ack = ReportingAck() with { State = "loadedAtNeedsRestart" };
        var wire = JsonSerializer.Serialize(ack, RedisClusterBus.JsonOptions);

        JsonSerializer.Deserialize<ModuleSwapAck>(wire, RedisClusterBus.JsonOptions)!.ToReport()!.State
            .Should().Be(ReplicaTypeState.LoadedAtNeedsRestart);
    }

    [Fact]
    public void An_older_build_s_ack_carries_no_report()
    {
        new ModuleSwapAck("replica-B", TypeId, V, Now).ToReport().Should().BeNull();
        Nudge().ToReport().Should().BeNull();
        (Nudge() with { State = "loadedAt", SafeMode = "off", Incarnation = Incarnation, Sequence = 1 })
            .ToReport().Should().BeNull("the nudge is a request, never a report");
    }

    [Theory]
    [InlineData(ReplicaTypeState.LoadedAt, true)]
    [InlineData(ReplicaTypeState.LoadedAtNeedsRestart, true)]
    [InlineData(ReplicaTypeState.RegisteredAtNothingRunning, true)]
    [InlineData(ReplicaTypeState.Booting, false)]
    [InlineData(ReplicaTypeState.Starting, false)]
    [InlineData(ReplicaTypeState.Mixed, false)]
    [InlineData(ReplicaTypeState.NotRegistered, false)]
    public void Only_a_state_that_names_one_version_carries_it(ReplicaTypeState state, bool carries) =>
        ModuleSwapReporter.VersionOf(new TypeRuntimeState(TypeId, state, V, SafeModeCause.Off, []))
            .Should().Be(carries ? V : null);

    [Fact]
    public async Task A_state_that_names_no_version_publishes_the_sentinel()
    {
        var reporter = await BootedAsync(TypeId);

        await reporter.PublishNowAsync(TypeId);

        Acks().Single().LoadedVersion.Should().Be(ModuleSwapAck.Sentinel);
    }

    [Fact]
    public async Task A_registration_at_no_version_publishes_the_sentinel()
    {
        var reporter = await BootedAsync(TypeId);
        Register(TypeId, version: null);

        await reporter.PublishNowAsync(TypeId);

        Acks().Single().LoadedVersion.Should().Be(ModuleSwapAck.Sentinel);
    }

    [Theory]
    [InlineData("2.0.0")]
    [InlineData("0.0.0")]
    [InlineData("10.4.1-rc.1")]
    [InlineData("~not-at-a-version-")]
    public void The_sentinel_never_equals_a_version_under_the_frozen_exact_match_rule(string target)
    {
        string.Equals(ModuleSwapAck.Sentinel, target, StringComparison.Ordinal).Should().BeFalse();
        SemVer.TryParse(ModuleSwapAck.Sentinel, out _).Should().BeFalse();
    }

    [Fact]
    public void The_sentinel_is_not_the_nudge() =>
        new ModuleSwapAck(ReplicaId, TypeId, ModuleSwapAck.Sentinel, Now).IsAnnounceNudge.Should().BeFalse();

    [Fact]
    public async Task Every_publish_is_folded_into_this_process_s_coordinator()
    {
        var reporter = await BootedAsync(TypeId);
        var folded = new List<ModuleSwapAck>();
        reporter.FoldPublishesInto((ack, _) =>
        {
            folded.Add(ack);
            return Task.CompletedTask;
        });

        await reporter.PublishNowAsync(TypeId);

        folded.Should().Equal(Acks());
    }

    [Fact]
    public async Task Its_own_reconcile_re_announces_once_boot_has_finished()
    {
        Targetable(TypeId);
        NewReporter();

        var reconcile = _bus.TriggerReconcileAsync(ClusterChannels.ModuleSwapAck);
        reconcile.IsCompleted.Should().BeFalse("a reconnect before boot has finished waits for it");
        Acks().Should().BeEmpty();

        _records.MarkBootFinished();

        await reconcile.WaitAsync(TimeSpan.FromSeconds(10));
        Acks().Should().ContainSingle().Which.ModuleId.Should().Be(TypeId);
    }

    [Fact]
    public async Task A_reconcile_that_stopping_ends_announces_nothing()
    {
        Targetable(TypeId);
        NewReporter();
        var reconcile = _bus.TriggerReconcileAsync(ClusterChannels.ModuleSwapAck);

        _stopping.Cancel();

        await reconcile.WaitAsync(TimeSpan.FromSeconds(10));
        Acks().Should().BeEmpty();
    }

    private async Task<ModuleSwapReporter> BootedAsync(params string[] targetable)
    {
        Targetable(targetable);
        var reporter = NewReporter();
        _records.MarkBootFinished();
        await reporter.AnnounceAllLoadedAsync();
        _bus.Published.Clear();
        return reporter;
    }

    private ModuleSwapReporter NewReporter(TimeProvider? time = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(ReplicaId);
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(Now);
        return new ModuleSwapReporter(
            _bus, identity, _process, clock, _records, _targetable,
            time ?? _time, Options.Create(new PluginsOptions { RuntimePublishWindow = Window }),
            NullLogger<ModuleSwapReporter>.Instance);
    }

    private void Targetable(params string[] typeIds)
    {
        foreach (var typeId in typeIds)
        {
            _targetable.Add(typeId);
        }
    }

    private void Unreadable(bool unreadable) =>
        _targetable.Fault = unreadable ? () => new TimeoutException("database unreachable") : null;

    private void Register(string typeId, string? version)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        _registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, version).Should().BeTrue();
    }

    private static ModuleSwapAck Nudge() =>
        new("replica-leader", ModuleSwapAck.AnnounceNudgePluginType, string.Empty, Now);

    private List<ModuleSwapAck> Acks()
    {
        lock (_bus.Published)
        {
            return _bus.Published
                .Where(p => p.Channel == ClusterChannels.ModuleSwapAck)
                .Select(p => p.Payload)
                .OfType<ModuleSwapAck>()
                .ToList();
        }
    }

    private static Task Eventually(Func<bool> condition) => Spin.UntilAsync(condition);
}
