using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Workloads.PluginRoll;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class PluginRollStageTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private const string Source = "55555555-5555-5555-5555-555555555555";
    private const string Group = "zwave";
    private const string Target = "2.6.0";
    private const string Old = "2.5.0";
    private const string Peer = "reeve-backend-0";
    private const string Self = "reeve-backend-1";
    private const string Successor = "reeve-backend-2";
    private static readonly Guid GroupInstance = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid InstanceA = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
    private static readonly Guid PeerInc = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    private readonly Guid _intent = Guid.NewGuid();
    private readonly InMemoryPluginRollTurns _db = new();
    private readonly FaultyTurns _turns;
    private readonly FakeCoordinator _coordinator = new();
    private readonly FakeCensus _census = new();
    private readonly IHostBuildConsensus _hostBuilds = Substitute.For<IHostBuildConsensus>();
    private readonly IPluginRuntimeState _runtime = Substitute.For<IPluginRuntimeState>();
    private ReplicaProcessIdentity _process;
    private readonly IOwnershipCoordinationMode _coordinationMode = Substitute.For<IOwnershipCoordinationMode>();
    private readonly IReplicaIdentity _identity = Substitute.For<IReplicaIdentity>();
    private readonly IHostApplicationLifetime _lifetime = Substitute.For<IHostApplicationLifetime>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly RecordingPublisher _publisher = new();
    private readonly RecordingQueue _queue = new();
    private readonly IWorkloadUpdateReadService _updates = Substitute.For<IWorkloadUpdateReadService>();
    private readonly IWorkloadUpdateIntentRepository _intentRepository = Substitute.For<IWorkloadUpdateIntentRepository>();
    private IReadOnlyList<WorkloadUpdateIntent> _cohortMembers = [];
    private readonly RecordingDiagnostics _diagnostics = new();
    private readonly Reeve.Infrastructure.Plugins.IPluginArtifactRetention _retention =
        Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactRetention>();
    private readonly Clock _clock = new(T0);
    private readonly CancellationTokenSource _tenure = new();
    private PluginRollOptions _options = new() { FleetSize = 2 };
    private TypeRuntimeState _own = new(Group, ReplicaTypeState.LoadedAt, Old, SafeModeCause.Off, []);
    private Exception? _ownThrows;
    private long _sequence;

    public PluginRollStageTests()
    {
        _turns = new FaultyTurns(_db);
        _identity.ReplicaId.Returns(Self);
        _process = new ReplicaProcessIdentity(_identity);
        _coordinationMode.IsClustered.Returns(true);
        _lifetime.ApplicationStopping.Returns(_stopping.Token);
        _runtime.Read(Arg.Any<string>()).Returns(_ => _ownThrows is { } ex ? throw ex : _own);
        _census.Members = [new(Peer, PeerInc), new(Self, SelfInc)];
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old);
        _updates.GetIntentAsync(_intent, Arg.Any<CancellationToken>()).Returns(Intent(_intent, terminal: false));
        _intentRepository.GetCohortAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => _cohortMembers);
    }

    private Guid SelfInc => _process.Local.ProcessId;

    public void Dispose()
    {
        _stopping.Dispose();
        _tenure.Dispose();
    }

    private PluginRollStage NewStage(Func<IModuleSwapCoordinator>? build = null)
    {
        var scopes = new ServiceCollection().AddScoped(_ => _updates).AddScoped(_ => _intentRepository).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        return new PluginRollStage(
            new Lazy<IModuleSwapCoordinator>(build ?? (() => _coordinator)), _turns, _census, _hostBuilds, _runtime,
            _process, _coordinationMode, _identity, _lifetime, _publisher, _queue, Options.Create(_options),
            scopes, _diagnostics, _diagnostics, _retention, _clock,
            NullLogger<PluginRollStage>.Instance);
    }

    [Fact]
    public async Task A_single_member_census_without_a_fleet_size_proceeds_as_a_fleet_of_one()
    {
        _options = new PluginRollOptions();
        _census.Members = [new(Self, SelfInc)];
        Own(ReplicaTypeState.LoadedAt, Old);

        Working(await UpAsync(NewStage()));

        _queue.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Self);
    }

    [Fact]
    public async Task An_unclustered_host_is_a_fleet_of_one_even_when_a_larger_target_is_configured()
    {
        _options = new PluginRollOptions { FleetSize = 3 };
        _coordinationMode.IsClustered.Returns(false);
        _census.Members = [new(Self, SelfInc)];
        Own(ReplicaTypeState.LoadedAt, Old);

        Working(await UpAsync(NewStage()));

        _queue.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Self);
    }

    [Fact]
    public async Task Membership_growth_or_shrink_mid_walk_without_a_fleet_size_neither_changes_the_target_nor_stalls()
    {
        _options = new PluginRollOptions();
        var stage = NewStage();

        Working(await UpAsync(stage)).Detail.Should().Contain(Peer);
        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
        var successor = Guid.NewGuid();
        Publish(Successor, successor, ReplicaTypeState.LoadedAt, Old);
        _census.Members = [new(Peer, PeerInc), new(Self, SelfInc), new(Successor, successor)];

        var grown = Working(await UpAsync(stage));
        grown.Detail.Should().Contain(Peer).And.NotContain("FleetSize").And.NotContain("waiting for the fleet");

        _census.Members = [new(Self, SelfInc)];
        var shrunk = Working(await UpAsync(stage));
        shrunk.Detail.Should().NotContain("FleetSize").And.NotContain("waiting for the fleet");
        _queue.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Self);
    }

    [Fact]
    public async Task Every_walk_tells_the_coordinator_which_replicas_are_live_and_a_census_fault_tells_it_nothing()
    {
        var stage = NewStage();

        Working(await UpAsync(stage));
        _coordinator.Retained.Should().ContainSingle().Which.Should().BeEquivalentTo(Peer, Self);

        _census.Throws = new InvalidOperationException("members unreachable");
        Working(await UpAsync(stage));
        _coordinator.Retained.Should().HaveCount(1, "an unknown census must not make every peer look gone");
    }

    [Theory]
    [InlineData("census")]
    [InlineData("empty census")]
    public async Task A_census_fault_or_an_empty_census_without_a_fleet_size_decides_nothing(string fault)
    {
        _options = new PluginRollOptions();
        FleetAtTarget();
        if (fault == "census")
            _census.Throws = new InvalidOperationException("members unreachable");
        else
            _census.Members = [];
        var stage = NewStage();

        Working(await UpAsync(stage));
        PeerAnswers();
        Working(await UpAsync(stage));

        NothingSent();
        (await RowAsync()).Halted.Should().BeFalse();
    }

    [Fact]
    public async Task Give_up_ends_a_roll_that_is_waiting_for_the_fleet()
    {
        _options = new PluginRollOptions { FleetSize = 3 };
        var stage = NewStage();

        Working(await UpAsync(stage)).Detail.Should().Contain("waiting for the fleet: 2 of 3");
        (await _db.GiveUpAsync(Group, _intent, "alice", default)).Should().BeTrue();
        var outcome = await UpAsync(stage);

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        outcome.Detail.Should().Contain("alice").And.Contain($"pin: committed at {Target}")
            .And.EndWith($"no replica reports {Target}");
        NothingSent();
    }

    [Fact]
    public async Task The_explicit_fleet_target_stays_fixed_when_membership_changes_during_the_roll()
    {
        _options = new PluginRollOptions { FleetSize = 2 };
        _census.Members = [new(Self, SelfInc)];
        var stage = NewStage();

        var first = await UpAsync(stage);
        first.Detail.Should().Contain("waiting for the fleet: 1 of 2");
        _census.Members = [new(Peer, PeerInc), new(Self, SelfInc), new(Successor, Guid.NewGuid())];

        Working(await UpAsync(stage));
        _publisher.Turns.Should().ContainSingle();

        _census.Members = [new(Self, SelfInc)];
        var shrunk = await UpAsync(stage);
        shrunk.Detail.Should().Contain("waiting for the fleet: 1 of 2").And.NotContain("of 3");
    }

    private WorkloadUpdateStageContext Context(Guid? intentId = null, string group = Group) => new()
    {
        IntentId = intentId ?? _intent,
        GroupInstanceId = GroupInstance,
        GroupId = group,
        SourceKey = Source,
        FromVersion = Old,
        ToVersion = Target,
        Workloads = [Workload("controller"), Workload("ui")],
    };

    private static WorkloadUpdateStageWorkload Workload(string id) => new()
    {
        WorkloadId = id,
        PreviousSpec = null,
        TargetSpec = new WorkloadDesiredSpec
        {
            GroupInstanceId = GroupInstance,
            GroupId = Group,
            WorkloadId = id,
            InstanceId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            Inst8 = "bbbbbbbb",
            Provider = KubernetesProvider.Id,
            ResourceName = $"reeve-{id}",
            SecretName = $"reeve-{id}-secret",
            Labels = new Dictionary<string, string>(),
            Image = "registry.example.com/acme/zwave@sha256:deadbeef",
            Kind = WorkloadKind.Service,
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            SpecHash = "hash-" + id,
        },
    };

    private static readonly (Guid, string)[] BothLagCodes =
        [(GroupInstance, "workload.controller.module_swap_incomplete"), (GroupInstance, "workload.ui.module_swap_incomplete")];

    private static FaultOccurrences Fault(string replica, Guid incarnation, long sequence, string reason, string version = Target) =>
        new(new OccurrenceKey(replica, incarnation, new FaultSubject.Instance(InstanceA), version), Group, sequence, sequence, 1, reason, T0);

    private void Publish(
        string replica, Guid incarnation, ReplicaTypeState state, string? version,
        SafeModeCause safeMode = SafeModeCause.Off, params FaultOccurrences[] occurrences) =>
        _coordinator.Put(new ReplicaTypeReport(replica, Group, incarnation, ++_sequence, state, version, safeMode, occurrences));

    private void Own(ReplicaTypeState state, string? version, SafeModeCause safeMode = SafeModeCause.Off, params FaultOccurrences[] occurrences)
        => _own = new TypeRuntimeState(Group, state, version, safeMode, occurrences);

    private void FleetAtTarget()
    {
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target);
        Own(ReplicaTypeState.LoadedAt, Target);
    }

    private void PeerAnswers() => Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target);

    private async Task<StageOutcome> UpAsync(
        PluginRollStage stage, WorkloadUpdateStageContext? context = null, CancellationToken? tenure = null) =>
        await stage.UpAsync(context ?? Context(), tenure ?? _tenure.Token);

    private async Task<PluginRollRow> RowAsync(string group = Group) => (await _db.ReadAsync(group, default))!;

    private async Task TurnEndedAsync(string replica, TurnOutcome outcome, string reason)
    {
        await _db.AdoptAsync(Group, _intent, Target, null, default);
        var turn = Guid.NewGuid();
        (await _db.ClaimAsync(Group, _intent, Target, replica, turn, default)).Should().BeTrue();
        (await _db.ReleaseAsync(Group, _intent, turn, replica, outcome, reason, Guid.NewGuid(), default)).Should().BeTrue();
    }

    private void Elapse(TimeSpan by)
    {
        _clock.Advance(by);
        _db.Advance(by);
    }

    private async Task<Guid> ClaimedAsync(string replica)
    {
        await _db.AdoptAsync(Group, _intent, Target, null, default);
        var turn = Guid.NewGuid();
        (await _db.ClaimAsync(Group, _intent, Target, replica, turn, default)).Should().BeTrue();
        return turn;
    }

    private async Task RetryAsync() =>
        (await _db.RetryAsync(Group, _intent, (await RowAsync()).ShownHaltId!.Value, "alice", default)).Should().BeTrue();

    private void NothingSent()
    {
        _publisher.Turns.Should().BeEmpty();
        _queue.Turns.Should().BeEmpty();
        _coordinator.Nudges.Should().Be(0);
    }

    private static StageOutcome Working(StageOutcome outcome)
    {
        outcome.Kind.Should().Be(StageOutcomeKind.Working);
        return outcome;
    }

    private static void Halted(StageOutcome outcome, string replica, Guid haltId) =>
        Working(outcome).Detail.Should().Contain("halted").And.Contain(replica).And.Contain(haltId.ToString());

    private async Task WalkToDoneAsync(PluginRollStage stage)
    {
        FleetAtTarget();
        Working(await UpAsync(stage));
        PeerAnswers();
        (await UpAsync(stage)).Kind.Should().Be(StageOutcomeKind.Done);
    }

    [Fact]
    public async Task A_fleet_that_already_reports_the_target_is_asked_then_done_without_a_turn()
    {
        var stage = NewStage();
        FleetAtTarget();

        Working(await UpAsync(stage));
        _coordinator.Nudges.Should().Be(1);
        PeerAnswers();
        var outcome = await UpAsync(stage);

        outcome.Kind.Should().Be(StageOutcomeKind.Done);
        _publisher.Turns.Should().BeEmpty();
        _queue.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task An_application_update_rolls_no_plugin_and_is_done_at_once()
    {
        var context = Context() with { SourceKey = Reeve.Infrastructure.Applications.ApplicationManifestSource.SourceKey };

        var outcome = await UpAsync(NewStage(), context);

        outcome.Kind.Should().Be(StageOutcomeKind.Done);
        _coordinator.Commits.Should().BeEmpty();
        _publisher.Turns.Should().BeEmpty();
        _queue.Turns.Should().BeEmpty();
        (await _db.ReadAsync(Group, default)).Should().BeNull();
    }

    [Fact]
    public async Task An_application_update_can_be_walked_back_past_the_roll_and_a_plugin_update_cannot()
    {
        var stage = NewStage();

        (await stage.DownAsync(
                Context() with { SourceKey = Reeve.Infrastructure.Applications.ApplicationManifestSource.SourceKey },
                _tenure.Token))
            .Kind.Should().Be(StageOutcomeKind.Done);
        (await stage.DownAsync(Context(), _tenure.Token)).Kind.Should().Be(StageOutcomeKind.Failed);
    }

    [Fact]
    public async Task A_lagging_fleet_sends_the_head_one_turn_and_names_it()
    {
        var outcome = await UpAsync(NewStage());

        Working(outcome).Detail.Should().Contain(Peer).And.NotContain(Self);
        _publisher.Turns.Should().ContainSingle().Which.Should().Be(
            new PluginInstallEvent(Source, Group, Target, "Native", Self, TargetReplicaId: Peer, IntentId: _intent));
        _queue.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task Cohort_ordinal_zero_runs_the_plugin_roll()
    {
        var context = Context() with { Cohort = new WorkloadUpdateCohortPlace(Guid.NewGuid(), 0, 2) };

        Working(await UpAsync(NewStage(), context));

        _publisher.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task Later_cohort_members_wait_until_ordinal_zero_finishes_the_plugin_roll()
    {
        var cohortId = Guid.NewGuid();
        var first = WorkloadUpdateIntent.Create(Guid.NewGuid(), Guid.NewGuid(), Old, Target, T0,
            new WorkloadUpdateCohortPlace(cohortId, 0, 2));
        _cohortMembers = [first];
        var context = Context() with { Cohort = new WorkloadUpdateCohortPlace(cohortId, 1, 2) };
        var stage = NewStage();

        var waiting = await UpAsync(stage, context);
        waiting.Kind.Should().Be(StageOutcomeKind.Working);
        waiting.Detail.Should().Contain("first cohort member");
        NothingSent();

        RecordRollStage(first, WorkloadUpdateStages.CommitVersion, StageEntryState.Done);
        (await UpAsync(stage, context)).Kind.Should().Be(StageOutcomeKind.Working);
        NothingSent();

        RecordRollStage(first, PluginRollStage.StageId, StageEntryState.Working);
        (await UpAsync(stage, context)).Kind.Should().Be(StageOutcomeKind.Working);
        NothingSent();

        RecordRollStage(first, PluginRollStage.StageId, StageEntryState.Done);
        (await UpAsync(stage, context)).Kind.Should().Be(StageOutcomeKind.Done);
        NothingSent();
    }

    [Fact]
    public async Task A_terminal_plugin_roll_failure_of_ordinal_zero_fails_later_members()
    {
        var cohortId = Guid.NewGuid();
        var first = WorkloadUpdateIntent.Create(Guid.NewGuid(), Guid.NewGuid(), Old, Target, T0,
            new WorkloadUpdateCohortPlace(cohortId, 0, 2));
        RecordRollStage(first, PluginRollStage.StageId, StageEntryState.Failed);
        first.Fail("the fleet roll failed", T0);
        first.MarkRollbackFailed("the plugin version could not be rolled back", T0);
        _cohortMembers = [first];
        var context = Context() with { Cohort = new WorkloadUpdateCohortPlace(cohortId, 1, 2) };

        var outcome = await UpAsync(NewStage(), context);

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        outcome.Detail.Should().Contain("plugin roll did not finish successfully");
        NothingSent();
    }

    [Fact]
    public async Task A_terminal_plugin_roll_failure_passes_its_journal_detail_to_later_members()
    {
        const string rollDetail = "fleet roll failed on reeve-backend-2";
        var cohortId = Guid.NewGuid();
        var first = WorkloadUpdateIntent.Create(Guid.NewGuid(), Guid.NewGuid(), Old, Target, T0,
            new WorkloadUpdateCohortPlace(cohortId, 0, 2));
        RecordRollStage(first, PluginRollStage.StageId, StageEntryState.Failed, rollDetail);
        first.Fail("the fleet roll failed", T0);
        first.MarkRollbackFailed("the plugin version could not be rolled back", T0);
        _cohortMembers = [first];
        var context = Context() with { Cohort = new WorkloadUpdateCohortPlace(cohortId, 1, 2) };

        var outcome = await UpAsync(NewStage(), context);

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        outcome.Detail.Should().EndWith($": {rollDetail}");
        NothingSent();
    }

    [Fact]
    public async Task A_terminal_ordinal_zero_without_a_roll_journal_fails_later_members()
    {
        var cohortId = Guid.NewGuid();
        var first = WorkloadUpdateIntent.Create(Guid.NewGuid(), Guid.NewGuid(), Old, Target, T0,
            new WorkloadUpdateCohortPlace(cohortId, 0, 2));
        first.Fail("failed before plugin roll", T0);
        first.MarkRollbackFailed("rollback ended", T0);
        _cohortMembers = [first];
        var context = Context() with { Cohort = new WorkloadUpdateCohortPlace(cohortId, 1, 2) };

        var outcome = await UpAsync(NewStage(), context);

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        outcome.Detail.Should().Contain("ended before its plugin roll was recorded");
        NothingSent();
    }

    [Fact]
    public async Task A_single_intent_still_runs_the_plugin_roll()
    {
        Working(await UpAsync(NewStage(), Context()));

        _publisher.Turns.Should().ContainSingle();
    }

    private static void RecordRollStage(
        WorkloadUpdateIntent intent, string stageId, StageEntryState state, string? detail = null)
        => intent.RecordStageJournal(new Reeve.Pipeline.PipelineJournal(
            [new Reeve.Pipeline.StageEntry(stageId, T0, Reeve.Pipeline.PipelineDirection.Forward, state, detail)],
            Reeve.Pipeline.PipelineDirection.Forward,
            Reeve.Pipeline.PipelineState.Running));

    [Fact]
    public async Task The_head_is_sent_its_turn_again_only_after_nudge_retry()
    {
        _options = new PluginRollOptions { FleetSize = 2, NudgeRetrySeconds = 20 };
        var stage = NewStage();

        await UpAsync(stage);
        _clock.Advance(TimeSpan.FromSeconds(19));
        await UpAsync(stage);
        _publisher.Turns.Should().HaveCount(1);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await UpAsync(stage);
        _publisher.Turns.Should().HaveCount(2);
    }

    [Fact]
    public async Task Each_update_keeps_its_own_turn_memory()
    {
        var stage = NewStage();
        var other = Guid.NewGuid();

        await UpAsync(stage);
        _clock.Advance(TimeSpan.FromSeconds(10));
        await UpAsync(stage, Context(other, "hue"));
        await UpAsync(stage);

        _publisher.Turns.Select(t => (t.PluginTypeId, t.IntentId)).Should().Equal((Group, _intent), ("hue", other));
    }

    [Fact]
    public async Task A_turn_whose_send_throws_is_sent_again_on_the_next_call()
    {
        _publisher.FailNext = new InvalidOperationException("broker down");
        var stage = NewStage();

        Working(await UpAsync(stage)).Detail.Should().Contain("broker down");
        await UpAsync(stage);

        _publisher.Attempts.Should().Be(2);
        _publisher.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task A_census_that_cannot_be_read_sends_nothing_and_is_never_done()
    {
        FleetAtTarget();
        _census.Throws = new InvalidOperationException("members unreachable");
        var stage = NewStage();

        Working(await UpAsync(stage)).Detail.Should().Contain("members unreachable");
        PeerAnswers();
        Working(await UpAsync(stage));

        NothingSent();
    }

    [Fact]
    public async Task Lag_raises_the_swap_issue_on_every_workload_of_the_group()
    {
        await UpAsync(NewStage());

        _diagnostics.Raised.Should().BeEquivalentTo(BothLagCodes);
        _diagnostics.Cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task A_standing_halt_raises_its_lag_once_until_it_changes_or_a_new_tenure_starts()
    {
        var stage = NewStage();
        await TurnEndedAsync(Peer, TurnOutcome.Failed, "the activation threw: boom");

        await UpAsync(stage);
        Elapse(TimeSpan.FromMinutes(10));
        await UpAsync(stage);
        _diagnostics.Raised.Should().BeEquivalentTo(BothLagCodes);

        _diagnostics.Raised.Clear();
        using var nextTenure = new CancellationTokenSource();
        await UpAsync(stage, tenure: nextTenure.Token);
        _diagnostics.Raised.Should().BeEquivalentTo(BothLagCodes);
    }

    [Fact]
    public async Task A_live_turn_raises_its_lag_once_while_its_age_grows()
    {
        var stage = NewStage();
        await ClaimedAsync(Peer);

        var first = await UpAsync(stage);
        Elapse(TimeSpan.FromSeconds(5));
        var later = await UpAsync(stage);

        later.Detail.Should().NotBe(first.Detail);
        _diagnostics.Raised.Should().BeEquivalentTo(BothLagCodes);
        _diagnostics.Diagnostics.Should().NotBeEmpty().And.OnlyContain(issue => issue.Message.Contains($"{Peer}'s turn is running"));
    }

    [Fact]
    public async Task A_lag_that_changes_is_raised_again()
    {
        var stage = NewStage();
        await UpAsync(stage);
        _diagnostics.Raised.Clear();

        await TurnEndedAsync(Peer, TurnOutcome.Failed, "the activation threw: boom");
        await UpAsync(stage);

        _diagnostics.Raised.Should().BeEquivalentTo(BothLagCodes);
        _diagnostics.Diagnostics.Last().Message.Should().Contain("halted");
    }

    [Fact]
    public async Task Done_clears_the_swap_issue_and_raises_none()
    {
        var stage = NewStage();
        FleetAtTarget();
        await UpAsync(stage);
        PeerAnswers();
        _diagnostics.Raised.Clear();

        (await UpAsync(stage)).Kind.Should().Be(StageOutcomeKind.Done);

        _diagnostics.Cleared.Should().BeEquivalentTo(BothLagCodes);
        _diagnostics.ClearedIntentIds.Should().NotBeEmpty().And.OnlyContain(id => id == _intent).And.HaveCount(2);
        _diagnostics.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task Done_reclaims_the_shared_store_once_for_the_version_the_update_replaced()
    {
        var reclaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retention.ReclaimAsync(default, "", "", null, default).ReturnsForAnyArgs(_ =>
        {
            reclaimed.SetResult();
            return Task.CompletedTask;
        });
        var stage = NewStage();
        await WalkToDoneAsync(stage);

        await reclaimed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await _retention.Received(1).ReclaimAsync(
            Guid.Parse(Source), Group, Target, Old, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reclaim_that_is_still_waiting_for_its_locks_does_not_hold_the_walk()
    {
        _retention.ReclaimAsync(default, "", "", null, default).ReturnsForAnyArgs(new TaskCompletionSource().Task);
        var stage = NewStage();

        var walk = WalkToDoneAsync(stage);

        await walk.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_roll_still_waiting_reclaims_nothing()
    {
        await UpAsync(NewStage());

        await _retention.DidNotReceiveWithAnyArgs().ReclaimAsync(default, "", "", null, default);
    }

    [Fact]
    public async Task Done_drops_the_memory_so_a_later_call_asks_again()
    {
        var stage = NewStage();
        await WalkToDoneAsync(stage);

        var replay = await UpAsync(stage);

        Working(replay);
        _coordinator.Nudges.Should().Be(2);
    }

    [Fact]
    public async Task The_lag_issue_is_a_warning_naming_the_target_the_replica_and_the_halt_id()
    {
        await TurnEndedAsync(Peer, TurnOutcome.Failed, "the activation threw: boom");
        var haltId = (await RowAsync()).ShownHaltId!.Value;

        await UpAsync(NewStage());

        var issue = _diagnostics.Diagnostics.Should().HaveCount(2).And.Subject.First();
        issue.Severity.Should().Be(WorkloadDiagnosticSeverity.Warning);
        issue.Message.Should().Contain(Target).And.Contain(Peer).And.Contain(haltId.ToString());
        issue.Metadata!["pluginTypeId"].Should().Be(Group);
        issue.Metadata["targetVersion"].Should().Be(Target);
        issue.Metadata["replicaId"].Should().Be(Peer);
        issue.Metadata["haltId"].Should().Be(haltId.ToString());
    }

    [Fact]
    public async Task A_halts_fix_hint_names_retry_and_give_up()
    {
        var stage = NewStage();
        await UpAsync(stage);
        var waiting = _diagnostics.Diagnostics.Last().FixHint;
        await TurnEndedAsync(Peer, TurnOutcome.Failed, "boom");

        await UpAsync(stage);

        var halted = _diagnostics.Diagnostics.Last().FixHint;
        halted.Should().Contain("Retry").And.Contain("Give up");
        waiting.Should().NotContain("Retry");
    }

    public static TheoryData<string> HaltKinds => new() { "a failed turn", "an unfinished turn", "a repeating fault" };

    [Theory]
    [MemberData(nameof(HaltKinds))]
    public async Task Every_halts_fix_hint_names_its_halt_id_retry_and_give_up(string kind)
    {
        var stage = NewStage();
        switch (kind)
        {
            case "a failed turn":
                await TurnEndedAsync(Peer, TurnOutcome.Failed, "boom");
                break;
            case "an unfinished turn":
                await ClaimedAsync(Peer);
                _db.Advance(TimeSpan.FromSeconds(31));
                break;
            case "a repeating fault":
                Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "boom"));
                await UpAsync(stage);
                await RetryAsync();
                Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 8, "boom"));
                break;
        }

        await UpAsync(stage);

        var hints = _diagnostics.Diagnostics.Select(d => d.FixHint).ToList();
        var hint = hints.Last();
        hint.Should().Contain((await RowAsync()).ShownHaltId!.Value.ToString()).And.Contain("Retry").And.Contain("Give up");
        if (kind == "an unfinished turn")
        {
            hint.Should().Contain(Peer);
        }
    }

    [Fact]
    public async Task A_halt_on_a_refused_build_says_what_retry_does_and_names_the_version_before()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off,
            Fault(Peer, PeerInc, 7, "declaration_mismatch: The plugin does not match its manifest at factory.displayName."));

        await UpAsync(stage);

        var hint = _diagnostics.Diagnostics.Last().FixHint!;
        hint.Should().Contain("Retry does not change that").And.Contain("acknowledges the refusal")
            .And.Contain("refused version pinned").And.Contain("Give up").And.Contain($"install {Old}");
        hint.Should().NotContain("runs the old code").And.NotContain("faults it");
    }

    [Fact]
    public async Task A_halt_on_another_fault_keeps_the_hint_that_offers_retry()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "restore threw"));

        await UpAsync(stage);

        var hint = _diagnostics.Diagnostics.Last().FixHint!;
        hint.Should().Contain("Retry the update's roll").And.NotContain("Retry does not change that");
    }

    [Fact]
    public async Task A_retry_after_a_refused_build_lets_the_roll_end_done_with_the_refused_version_pinned()
    {
        var stage = NewStage();
        var refusal = Fault(Peer, PeerInc, 7, "declaration_mismatch: The plugin does not match its manifest at factory.displayName.");
        Publish(Peer, PeerInc, ReplicaTypeState.RegisteredAtNothingRunning, Target, SafeModeCause.Off, refusal);
        Own(ReplicaTypeState.RegisteredAtNothingRunning, Target);
        Halted(await UpAsync(stage), Peer, (await RowAsync()).ShownHaltId!.Value);
        await RetryAsync();

        Working(await UpAsync(stage));
        Publish(Peer, PeerInc, ReplicaTypeState.RegisteredAtNothingRunning, Target, SafeModeCause.Off, refusal);
        var outcome = await UpAsync(stage);

        outcome.Kind.Should().Be(StageOutcomeKind.Done);
        (await RowAsync()).Halted.Should().BeFalse();
        _publisher.Turns.Should().BeEmpty();
        _queue.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_waiting_state_that_needs_a_hand_names_the_way_out()
    {
        _options = new PluginRollOptions { FleetSize = 2, NudgeRetrySeconds = 20, TurnBudgetSeconds = 60 };

        await TurnEndedAsync(Peer, TurnOutcome.DidNotRun, "not ready: the re-pull threw");
        await UpAsync(NewStage());
        HintOf().Should().Contain(Peer).And.Contain("Fix the reason").And.Contain("Give up");

        var stage = NewStage();
        await TurnEndedAsync(Self, TurnOutcome.Succeeded, "activated");
        await UpAsync(stage);
        _clock.Advance(TimeSpan.FromSeconds(60));
        await UpAsync(stage);
        HintOf().Should().Contain(Peer).And.Contain("Restart that replica").And.Contain("Give up");

        _hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(new HostBuildSplit("a: 1.0, b: 1.1", IsReadFault: false));
        await UpAsync(NewStage());
        HintOf().Should().Contain("Finish the host rollout").And.Contain("Give up");

        _hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns((HostBuildSplit?)null);
        _census.Members = [new(Self, SelfInc)];
        await UpAsync(NewStage());
        HintOf().Should().Contain("fleet size").And.Contain("Give up");

        string HintOf() => _diagnostics.Diagnostics.Last().FixHint!;
    }

    [Fact]
    public async Task The_coordinator_is_not_built_until_the_stage_is_first_called()
    {
        var built = 0;
        var stage = NewStage(() => { built++; return _coordinator; });

        built.Should().Be(0);
        await UpAsync(stage);
        built.Should().Be(1);
    }

    [Fact]
    public void The_plugin_roll_runs_after_the_version_commit_and_before_the_parameter_commit()
    {
        var pipeline = Pipeline<WorkloadUpdateStageContext>.Resolve(
        [
            new Anchor(WorkloadUpdateStages.CommitParams,
                StagePlacement.After(WorkloadUpdateStages.CommitVersion, WorkloadUpdateStages.CommitParamsOrdinal)),
            NewStage(),
            new Anchor(WorkloadUpdateStages.CommitVersion, StagePlacement.First),
        ]);

        pipeline.Order.Should().Equal(
            WorkloadUpdateStages.CommitVersion, PluginRollStage.StageId, WorkloadUpdateStages.CommitParams);
        pipeline.FirstIrreversibleStageId.Should().Be(PluginRollStage.StageId);
    }

    [Fact]
    public async Task Down_fails_because_a_reloaded_fleet_cannot_be_unloaded()
    {
        var outcome = await NewStage().DownAsync(Context(), CancellationToken.None);

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        outcome.Detail.Should().Contain(PluginRollStage.StageId);
        NothingSent();
        _coordinator.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task The_row_is_adopted_for_this_intent_on_the_first_call()
    {
        await UpAsync(NewStage());

        var row = await RowAsync();
        row.IntentId.Should().Be(_intent);
        row.TargetVersion.Should().Be(Target);
    }

    [Fact]
    public async Task Another_intents_row_is_not_adopted_while_the_library_reads_that_intent_open()
    {
        var owner = Guid.NewGuid();
        await _db.AdoptAsync(Group, owner, "2.4.0", null, default);
        _updates.GetIntentAsync(owner, Arg.Any<CancellationToken>()).Returns(Intent(owner, terminal: false));
        var stage = NewStage();

        Working(await UpAsync(stage)).Detail.Should().Contain(owner.ToString());
        (await RowAsync()).IntentId.Should().Be(owner);
        NothingSent();
        _coordinator.Commits.Should().BeEmpty("another update's walk must not see this update's pin move");

        _updates.GetIntentAsync(owner, Arg.Any<CancellationToken>()).Returns(Intent(owner, terminal: true));
        await UpAsync(stage);
        (await RowAsync()).IntentId.Should().Be(_intent);
    }

    [Fact]
    public async Task An_intent_the_library_no_longer_knows_counts_as_ended()
    {
        var owner = Guid.NewGuid();
        await _db.AdoptAsync(Group, owner, "2.4.0", null, default);
        _updates.GetIntentAsync(owner, Arg.Any<CancellationToken>()).Returns((WorkloadUpdateIntentResponse?)null);

        await UpAsync(NewStage());

        (await RowAsync()).IntentId.Should().Be(_intent);
    }

    [Fact]
    public async Task An_ended_intents_live_turn_holds_the_row_and_names_why()
    {
        var owner = Guid.NewGuid();
        await _db.AdoptAsync(Group, owner, "2.4.0", null, default);
        await _db.ClaimAsync(Group, owner, "2.4.0", Peer, Guid.NewGuid(), default);
        _updates.GetIntentAsync(owner, Arg.Any<CancellationToken>()).Returns(Intent(owner, terminal: true));

        var outcome = await UpAsync(NewStage());

        Working(outcome).Detail.Should().Contain(owner.ToString()).And.Contain("live");
        (await RowAsync()).IntentId.Should().Be(owner);
        NothingSent();
    }

    [Fact]
    public async Task An_ended_intents_unfinished_turn_holds_the_row_until_its_fence_bound()
    {
        var owner = Guid.NewGuid();
        await _db.AdoptAsync(Group, owner, "2.4.0", null, default);
        await _db.ClaimAsync(Group, owner, "2.4.0", Peer, Guid.NewGuid(), default);
        _db.Advance(TimeSpan.FromSeconds(31));
        _updates.GetIntentAsync(owner, Arg.Any<CancellationToken>()).Returns(Intent(owner, terminal: true));
        var stage = NewStage();
        var bound = (await RowAsync()).FenceBoundUtc!.Value;

        Working(await UpAsync(stage)).Detail.Should().Contain(owner.ToString()).And.Contain($"{bound:u}");
        (await RowAsync()).IntentId.Should().Be(owner);
        NothingSent();

        _db.Advance(TimeSpan.FromSeconds(120));
        await UpAsync(stage);
        (await RowAsync()).IntentId.Should().Be(_intent);
    }

    [Fact]
    public async Task The_pin_is_committed_on_every_call()
    {
        var stage = NewStage();

        await UpAsync(stage);
        await UpAsync(stage);
        await UpAsync(stage);

        _coordinator.Commits.Should().Equal(Enumerable.Repeat((Source, Group, Target), 3));
    }

    public static TheoryData<string, bool, bool> ReadFaults => new()
    {
        { "stopping", false, false },
        { "row", false, false },
        { "pin", true, true },
        { "consensus", true, true },
        { "census", false, true },
        { "empty census", false, true },
        { "reports", false, true },
        { "own", false, true },
        { "fault write", false, true },
    };

    [Theory]
    [MemberData(nameof(ReadFaults))]
    public async Task A_stopping_leader_and_each_read_fault_send_nothing(string fault, bool writesTheFault, bool triesThePin)
    {
        Own(ReplicaTypeState.LoadedAt, Old, SafeModeCause.Off, Fault(Self, SelfInc, 3, "restore threw"));
        var injected = new InvalidOperationException($"injected {fault}");
        switch (fault)
        {
            case "stopping": await _stopping.CancelAsync(); break;
            case "row": _turns.ReadThrows = injected; break;
            case "pin": _coordinator.CommitThrows = injected; break;
            case "consensus": _hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).ThrowsAsync(injected); break;
            case "census": _census.Throws = injected; break;
            case "empty census": _census.Members = []; break;
            case "reports": _coordinator.ReadThrows = injected; break;
            case "own": _ownThrows = injected; break;
            case "fault write": _turns.RecordThrows = injected; break;
        }

        var outcome = await UpAsync(NewStage());

        var detail = Working(outcome).Detail;
        detail.Should().Contain(fault switch
        {
            "stopping" => "stopping",
            "empty census" => "empty",
            _ => injected.Message,
        });
        NothingSent();
        var row = await _db.ReadAsync(Group, default);
        (row?.HaltedFaults.Count > 0).Should().Be(writesTheFault);
        _coordinator.Commits.Should().HaveCount(triesThePin ? 1 : 0);
    }

    [Fact]
    public async Task A_stopping_leader_neither_adopts_the_row_nor_commits_the_pin()
    {
        await _stopping.CancelAsync();

        await UpAsync(NewStage());

        (await _db.ReadAsync(Group, default)).Should().BeNull();
        _coordinator.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_consensus_that_throws_is_a_read_fault_and_not_a_split()
    {
        const string what = "builds 7.1.0 and 7.2.0";
        _hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(new HostBuildSplit(what));
        var split = Working(await UpAsync(NewStage())).Detail;
        _hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException(what));

        var unread = Working(await UpAsync(NewStage())).Detail;

        split.Should().Contain(what);
        unread.Should().Contain(what).And.NotBe(split);
        NothingSent();
    }

    [Fact]
    public async Task A_given_up_row_fails_the_stage_with_the_pin_result_and_clears_the_lag()
    {
        await TurnEndedAsync(Peer, TurnOutcome.Succeeded, "ok");
        (await _db.GiveUpAsync(Group, _intent, "alice", default)).Should().BeTrue();
        _coordinator.CommitThrows = new InvalidOperationException("grant table locked");

        var outcome = await UpAsync(NewStage());

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        outcome.Detail.Should().Contain("alice").And.Contain("grant table locked")
            .And.EndWith($"no replica reports {Target}");
        _diagnostics.Cleared.Should().BeEquivalentTo(BothLagCodes);
        _diagnostics.ClearedIntentIds.Should().NotBeEmpty().And.OnlyContain(id => id == _intent).And.HaveCount(2);
        _diagnostics.Raised.Should().BeEmpty();
        NothingSent();
    }

    [Fact]
    public async Task A_fault_at_the_target_in_a_peer_report_halts_and_is_written_into_the_row()
    {
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "restore threw"));

        var outcome = await UpAsync(NewStage());

        var row = await RowAsync();
        row.HaltedFaults.Should().ContainSingle().Which.Value.Should().Be(new RollFaultEntry(7, 1, "restore threw", Peer));
        Halted(outcome, Peer, row.ShownHaltId!.Value);
        outcome.Detail.Should().Contain("restore threw");
        NothingSent();
    }

    [Fact]
    public async Task A_halt_stays_marked_halted_while_host_builds_are_split()
    {
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "restore threw"));
        await UpAsync(NewStage());
        _hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(new HostBuildSplit("host builds differ"));

        var outcome = await UpAsync(NewStage());

        outcome.Kind.Should().Be(StageOutcomeKind.Working);
        var diagnostic = _diagnostics.Diagnostics.Last();
        diagnostic.Metadata.Should().NotBeNull();
        diagnostic.Metadata!.Should().ContainKey("intentId").WhoseValue.Should().Be(_intent.ToString("D"));
        diagnostic.Metadata!.Should().ContainKey("halted").WhoseValue.Should().Be(true);
        diagnostic.Metadata!.Should().ContainKey("haltId").WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task A_fault_at_the_target_in_this_replicas_own_read_halts()
    {
        Own(ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Self, SelfInc, 4, "registration failed"));

        var outcome = await UpAsync(NewStage());

        var row = await RowAsync();
        Halted(outcome, Self, row.ShownHaltId!.Value);
        row.HaltedFaults.Values.Should().ContainSingle().Which.ReplicaId.Should().Be(Self);
        NothingSent();
    }

    [Fact]
    public async Task A_fault_at_another_version_does_not_halt()
    {
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "old trouble", Old));

        await UpAsync(NewStage());

        (await RowAsync()).Halted.Should().BeFalse();
        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
    }

    [Fact]
    public async Task A_report_of_an_incarnation_the_census_does_not_name_does_not_halt()
    {
        var gone = Guid.NewGuid();
        Publish(Peer, gone, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, gone, 9, "a dead process"));

        await UpAsync(NewStage());

        (await RowAsync()).Halted.Should().BeFalse();
        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
    }

    [Fact]
    public async Task A_succeeded_turn_whose_restore_of_drained_state_threw_at_the_target_halts_through_its_occurrence()
    {
        await TurnEndedAsync(Peer, TurnOutcome.Succeeded, "activation succeeded; the replica reports loaded at 2.6.0");
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 11, "restoring drained state threw"));

        var outcome = await UpAsync(NewStage());

        Halted(outcome, Peer, (await RowAsync()).ShownHaltId!.Value);
        NothingSent();
    }

    [Fact]
    public async Task An_acknowledged_key_does_not_halt_again_at_its_sequence_and_does_at_a_higher_one()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "boom"));
        await UpAsync(stage);
        await RetryAsync();

        await UpAsync(stage);
        (await RowAsync()).Halted.Should().BeFalse();
        _queue.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Self);

        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 8, "boom again"));
        var outcome = await UpAsync(stage);
        Halted(outcome, Peer, (await RowAsync()).ShownHaltId!.Value);
    }

    [Fact]
    public async Task A_new_fault_while_halted_is_a_new_halt_the_old_halt_id_cannot_retry()
    {
        var stage = NewStage();
        var first = Fault(Peer, PeerInc, 7, "first");
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, first);
        await UpAsync(stage);
        var shown = (await RowAsync()).ShownHaltId!.Value;
        var second = Fault(Peer, PeerInc, 8, "second") with
        {
            Key = new OccurrenceKey(Peer, PeerInc, new FaultSubject.Registration(Group), Target),
        };
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, first, second);

        var outcome = await UpAsync(stage);

        var row = await RowAsync();
        row.HaltedFaults.Should().HaveCount(2);
        row.ShownHaltId.Should().NotBe(shown);
        Halted(outcome, Peer, row.ShownHaltId!.Value);
        (await _db.RetryAsync(Group, _intent, shown, "alice", default)).Should().BeFalse();
    }

    [Fact]
    public async Task This_replicas_auto_safe_mode_halts_again_in_a_new_incarnation()
    {
        Own(ReplicaTypeState.NotRegistered, null, SafeModeCause.AutoAfterBootFailures);
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target);
        Halted(await UpAsync(NewStage()), Self, (await RowAsync()).ShownHaltId!.Value);
        await RetryAsync();
        (await UpAsync(NewStage())).Detail.Should().NotContain("halted");

        _process = new ReplicaProcessIdentity(_identity);
        var reborn = _process.Local.ProcessId;
        _census.Members = [new(Peer, PeerInc), new(Self, reborn)];
        var outcome = await UpAsync(NewStage());

        Halted(outcome, Self, (await RowAsync()).ShownHaltId!.Value);
    }

    [Fact]
    public async Task Repeats_seen_while_the_halt_stood_do_not_halt_again_after_the_retry()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "boom"));
        await UpAsync(stage);
        var shown = (await RowAsync()).ShownHaltId;
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 9, "boom"));

        await UpAsync(stage);
        var refreshed = await RowAsync();
        refreshed.ShownHaltId.Should().Be(shown, "a repeat refreshes the listed fault in place");
        refreshed.HaltedFaults.Values.Single().LatestSequence.Should().Be(9);
        await RetryAsync();

        await UpAsync(stage);
        (await RowAsync()).Halted.Should().BeFalse();
    }

    [Fact]
    public async Task A_new_intents_adoption_resets_the_acknowledgements_so_a_process_that_failed_at_the_target_halts_at_once()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "boom"));
        await UpAsync(stage);
        await RetryAsync();
        (await _db.GiveUpAsync(Group, _intent, "alice", default)).Should().BeTrue();
        _updates.GetIntentAsync(_intent, Arg.Any<CancellationToken>()).Returns(Intent(_intent, terminal: true));
        var next = Guid.NewGuid();

        var outcome = await UpAsync(stage, Context(next));

        var row = await RowAsync();
        row.IntentId.Should().Be(next);
        Halted(outcome, Peer, row.ShownHaltId!.Value);
    }

    [Fact]
    public async Task Auto_safe_mode_halts_retry_acknowledges_it_and_a_new_incarnation_halts_again()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.NotRegistered, null, SafeModeCause.AutoAfterBootFailures);
        Halted(await UpAsync(stage), Peer, (await RowAsync()).ShownHaltId!.Value);
        await RetryAsync();

        await UpAsync(stage);
        (await RowAsync()).Halted.Should().BeFalse();
        _publisher.Turns.Should().BeEmpty("a replica in safe mode is never sent a turn");
        _queue.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Self);

        var reborn = Guid.NewGuid();
        _census.Members = [new(Peer, reborn), new(Self, SelfInc)];
        Publish(Peer, reborn, ReplicaTypeState.NotRegistered, null, SafeModeCause.AutoAfterBootFailures);
        Halted(await UpAsync(stage), Peer, (await RowAsync()).ShownHaltId!.Value);
    }

    [Fact]
    public async Task Manual_safe_mode_neither_halts_nor_holds_done_nor_is_sent_a_turn()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.NotRegistered, null, SafeModeCause.Manual);
        Own(ReplicaTypeState.LoadedAt, Target);

        Working(await UpAsync(stage));
        Publish(Peer, PeerInc, ReplicaTypeState.NotRegistered, null, SafeModeCause.Manual);
        var outcome = await UpAsync(stage);

        outcome.Kind.Should().Be(StageOutcomeKind.Done);
        (await RowAsync()).Halted.Should().BeFalse();
        _publisher.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fault_write_racing_a_retry_decides_again_on_the_next_call()
    {
        var stage = NewStage();
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "first"));
        await UpAsync(stage);
        var second = Fault(Peer, PeerInc, 8, "second") with
        {
            Key = new OccurrenceKey(Peer, PeerInc, new FaultSubject.Registration(Group), Target),
        };
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off, Fault(Peer, PeerInc, 7, "first"), second);
        _turns.BeforeRecord = () => RetryAsync();

        var raced = await UpAsync(stage);

        Working(raced).Detail.Should().Contain("changed");
        NothingSent();
        var outcome = await UpAsync(stage);
        var row = await RowAsync();
        Halted(outcome, Peer, row.ShownHaltId!.Value);
        row.HaltedFaults.Values.Should().ContainSingle().Which.Reason.Should().Be("second");
    }

    public static TheoryData<string> DurableHalts => new()
    {
        "a failed release",
        "an expired unreleased row",
        "a restart of the halted replica with a new id",
        "a restart with a pinned id",
        "a later loaded at the target from the halted replica",
        "a failover to a fresh stage",
        "a cold report store",
    };

    [Theory]
    [MemberData(nameof(DurableHalts))]
    public async Task Each_of_these_leaves_the_walk_halted(string what)
    {
        var stage = NewStage();
        if (what == "an expired unreleased row")
        {
            await ClaimedAsync(Peer);
            _db.Advance(TimeSpan.FromSeconds(31));
        }
        else
        {
            await TurnEndedAsync(Peer, TurnOutcome.Failed, "the activation threw: boom");
        }

        Halted(await UpAsync(stage), Peer, (await RowAsync()).ShownHaltId!.Value);
        switch (what)
        {
            case "a restart of the halted replica with a new id":
                _census.Members = [new(Successor, Guid.NewGuid()), new(Self, SelfInc)];
                Publish(Successor, _census.Members[0].Incarnation, ReplicaTypeState.LoadedAt, Target);
                break;
            case "a restart with a pinned id":
                _census.Members = [new(Peer, Guid.NewGuid()), new(Self, SelfInc)];
                Publish(Peer, _census.Members[0].Incarnation, ReplicaTypeState.LoadedAt, Target);
                break;
            case "a later loaded at the target from the halted replica":
                Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target);
                break;
            case "a failover to a fresh stage":
                stage = NewStage();
                break;
            case "a cold report store":
                _coordinator.Clear();
                break;
        }

        _clock.Advance(TimeSpan.FromMinutes(10));
        _db.Advance(TimeSpan.FromMinutes(10));
        var outcome = await UpAsync(stage);

        Halted(outcome, Peer, (await RowAsync()).ShownHaltId!.Value);
        NothingSent();
    }

    [Fact]
    public async Task A_budget_overrun_halts_once_naming_the_replica()
    {
        var stage = NewStage();
        var turn = await ClaimedAsync(Peer);
        _db.Advance(TimeSpan.FromSeconds(20));
        (await _db.RenewAsync(Group, _intent, turn, default)).Should().Be(RenewResult.Renewed);
        _db.Advance(TimeSpan.FromSeconds(281));
        (await _db.RenewAsync(Group, _intent, turn, default)).Should().Be(RenewResult.BudgetSpent);
        _db.Advance(TimeSpan.FromSeconds(30));

        var first = await UpAsync(stage);
        var shown = (await RowAsync()).ShownHaltId!.Value;
        _clock.Advance(TimeSpan.FromMinutes(5));
        var again = await UpAsync(stage);

        Halted(first, Peer, shown);
        again.Detail.Should().Be(first.Detail);
        (await RowAsync()).ShownHaltId.Should().Be(shown);
        NothingSent();
    }

    [Fact]
    public async Task A_live_claim_sends_nothing_even_from_a_fresh_stage()
    {
        await UpAsync(NewStage());
        _publisher.Turns.Clear();
        await ClaimedAsync(Peer);

        var outcome = await UpAsync(NewStage());

        Working(outcome).Detail.Should().Contain(Peer);
        NothingSent();
    }

    [Fact]
    public async Task A_draining_pod_holds_the_walk_until_its_successor_is_live()
    {
        var stage = NewStage();
        _census.Members = [new(Self, SelfInc)];

        Working(await UpAsync(stage)).Detail.Should().Contain("1 of 2");
        NothingSent();

        var successor = Guid.NewGuid();
        _census.Members = [new(Successor, successor), new(Self, SelfInc)];
        Publish(Successor, successor, ReplicaTypeState.LoadedAt, Old);
        await UpAsync(stage);
        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Successor);
    }

    [Fact]
    public async Task After_retry_the_next_call_sends_the_head_a_turn()
    {
        var stage = NewStage();
        await TurnEndedAsync(Peer, TurnOutcome.Failed, "boom");
        await UpAsync(stage);
        _publisher.Turns.Should().BeEmpty();

        await RetryAsync();
        await UpAsync(stage);

        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
    }

    [Fact]
    public async Task A_retry_sends_the_head_its_turn_at_once_even_within_nudge_retry()
    {
        var stage = NewStage();
        await UpAsync(stage);
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old, SafeModeCause.Off, Fault(Peer, PeerInc, 5, "boot at the target failed"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Halted(await UpAsync(stage), Peer, (await RowAsync()).ShownHaltId!.Value);
        await RetryAsync();
        _clock.Advance(TimeSpan.FromSeconds(1));

        await UpAsync(stage);

        _publisher.Turns.Should().HaveCount(2).And.OnlyContain(t => t.TargetReplicaId == Peer);
    }

    [Fact]
    public async Task A_turn_that_did_not_run_is_sent_again_after_nudge_retry_from_its_release_and_says_why()
    {
        _options = new PluginRollOptions { FleetSize = 2, NudgeRetrySeconds = 20 };
        var stage = NewStage();
        await UpAsync(stage);
        await TurnEndedAsync(Peer, TurnOutcome.DidNotRun, "not ready: the artifact store is unreachable");
        Elapse(TimeSpan.FromSeconds(1));

        var outcome = await UpAsync(stage);

        Working(outcome).Detail.Should().Contain(Peer).And.Contain("the artifact store is unreachable");
        _publisher.Turns.Should().ContainSingle();

        Elapse(TimeSpan.FromSeconds(18));
        await UpAsync(stage);
        _publisher.Turns.Should().ContainSingle();

        Elapse(TimeSpan.FromSeconds(1));
        await UpAsync(stage);
        _publisher.Turns.Should().HaveCount(2).And.OnlyContain(t => t.TargetReplicaId == Peer);

        Elapse(TimeSpan.FromSeconds(1));
        await UpAsync(stage);
        _publisher.Turns.Should().HaveCount(2);
    }

    [Fact]
    public async Task Turns_that_keep_not_running_are_sent_at_most_once_per_nudge_retry()
    {
        _options = new PluginRollOptions { FleetSize = 2, NudgeRetrySeconds = 30 };
        var stage = NewStage();
        await UpAsync(stage);

        for (var pass = 0; pass < 10; pass++)
        {
            await TurnEndedAsync(Peer, TurnOutcome.DidNotRun, "not ready: the re-pull threw");
            Elapse(TimeSpan.FromSeconds(2));
            await UpAsync(stage);
        }

        _publisher.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task A_new_tenure_does_not_resend_a_turn_that_did_not_run_within_nudge_retry()
    {
        var stage = NewStage();
        using var next = new CancellationTokenSource();
        await TurnEndedAsync(Peer, TurnOutcome.DidNotRun, "not ready: the re-pull threw");
        Elapse(TimeSpan.FromSeconds(1));

        await UpAsync(stage, tenure: next.Token);

        _publisher.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task A_turn_that_did_not_run_is_paced_by_the_rows_clock()
    {
        var stage = NewStage();
        await TurnEndedAsync(Peer, TurnOutcome.DidNotRun, "not ready: the re-pull threw");
        _clock.Advance(_options.NudgeRetry * 3);
        _db.Advance(TimeSpan.FromSeconds(1));
        await UpAsync(stage);
        _publisher.Turns.Should().BeEmpty();

        _db.Advance(_options.NudgeRetry);
        await UpAsync(stage);
        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
    }

    [Fact]
    public async Task After_a_turn_that_did_not_run_another_head_is_sent_its_turn_at_once()
    {
        var stage = NewStage();
        await TurnEndedAsync(Self, TurnOutcome.DidNotRun, "not ready: the re-pull threw");
        Elapse(TimeSpan.FromSeconds(1));

        await UpAsync(stage);

        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
    }

    [Fact]
    public async Task A_retry_after_a_turn_that_did_not_run_sends_the_head_its_turn_at_once()
    {
        var stage = NewStage();
        await TurnEndedAsync(Peer, TurnOutcome.DidNotRun, "not ready: the re-pull threw");
        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old, SafeModeCause.Off, Fault(Peer, PeerInc, 5, "boot at the target failed"));
        Halted(await UpAsync(stage), Peer, (await RowAsync()).ShownHaltId!.Value);
        await RetryAsync();
        Elapse(TimeSpan.FromSeconds(1));

        await UpAsync(stage);

        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
    }

    [Fact]
    public async Task A_head_whose_turn_succeeded_is_not_paced_by_its_release()
    {
        var stage = NewStage();
        await UpAsync(stage);
        await TurnEndedAsync(Peer, TurnOutcome.Succeeded, "activation succeeded");
        Elapse(TimeSpan.FromSeconds(1));

        await UpAsync(stage);

        _publisher.Turns.Should().HaveCount(2).And.OnlyContain(t => t.TargetReplicaId == Peer);
    }

    [Fact]
    public async Task A_new_tenure_sends_the_head_its_turn_at_once()
    {
        var stage = NewStage();
        using var next = new CancellationTokenSource();

        await UpAsync(stage);
        await UpAsync(stage, tenure: next.Token);

        _publisher.Turns.Should().HaveCount(2).And.OnlyContain(t => t.TargetReplicaId == Peer);
    }

    [Fact]
    public async Task This_replicas_turn_is_queued_in_process_and_a_peers_is_published_to_it()
    {
        var stage = NewStage();
        await UpAsync(stage);
        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);
        _queue.Turns.Should().BeEmpty();

        Publish(Peer, PeerInc, ReplicaTypeState.LoadedAt, Target);
        await UpAsync(stage);

        _queue.Turns.Should().ContainSingle().Which.Should().Be(
            new PluginInstallEvent(Source, Group, Target, "Native", Self, TargetReplicaId: Self, IntentId: _intent));
        _publisher.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task A_head_that_never_reports_shows_has_not_started_and_is_not_halted()
    {
        _coordinator.Clear();
        var stage = NewStage();

        Working(await UpAsync(stage)).Detail.Should().NotContain("has not started");
        _clock.Advance(_options.TurnBudget);
        var outcome = await UpAsync(stage);

        Working(outcome).Detail.Should().Contain(Peer).And.Contain("has not started").And.NotContain("halted");
        _publisher.Turns.Should().HaveCount(2).And.OnlyContain(t => t.TargetReplicaId == Peer);
        (await RowAsync()).Halted.Should().BeFalse();
    }

    [Fact]
    public async Task A_crashed_pods_stale_entry_holds_the_walk_until_it_leaves_the_census()
    {
        _options = new PluginRollOptions { FleetSize = 1 };
        _coordinator.Clear();
        Own(ReplicaTypeState.LoadedAt, Target);
        var stage = NewStage();

        Working(await UpAsync(stage));
        _publisher.Turns.Should().ContainSingle().Which.TargetReplicaId.Should().Be(Peer);

        _census.Members = [new(Self, SelfInc)];
        Working(await UpAsync(stage));
        (await UpAsync(stage)).Kind.Should().Be(StageOutcomeKind.Done);
    }

    private static WorkloadUpdateIntentResponse Intent(Guid id, bool terminal) => new()
    {
        Id = id,
        GroupInstanceId = GroupInstance,
        ToVersion = "2.4.0",
        Phase = terminal ? "Completed" : "Running",
        Direction = "Forward",
        Outcome = terminal ? "Completed" : "None",
        IsTerminal = terminal,
        CreatedAtUtc = T0,
        PhaseEnteredAtUtc = T0,
    };

    private sealed class Anchor(string id, StagePlacement placement) : IStage<WorkloadUpdateStageContext>
    {
        public string Id => id;

        public StagePlacement Placement => placement;

        public StageReversibility Reversibility => StageReversibility.Reversible;

        public StageBudget Budget => StageBudget.None;

        public ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Done);

        public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Done);
    }

    private sealed class FaultyTurns(InMemoryPluginRollTurns inner) : IPluginRollTurns
    {
        public Exception? ReadThrows { get; set; }

        public Exception? RecordThrows { get; set; }

        public Func<Task>? BeforeRecord { get; set; }

        public Task<PluginRollRow?> ReadAsync(string pluginTypeId, CancellationToken ct) =>
            ReadThrows is { } ex ? Task.FromException<PluginRollRow?>(ex) : inner.ReadAsync(pluginTypeId, ct);

        public Task<bool> AdoptAsync(string pluginTypeId, Guid intentId, string targetVersion, Guid? checkedOwner, CancellationToken ct) =>
            inner.AdoptAsync(pluginTypeId, intentId, targetVersion, checkedOwner, ct);

        public Task<bool> ClaimAsync(string pluginTypeId, Guid intentId, string targetVersion, string replicaId, Guid turnId, CancellationToken ct) =>
            inner.ClaimAsync(pluginTypeId, intentId, targetVersion, replicaId, turnId, ct);

        public Task<RenewResult> RenewAsync(string pluginTypeId, Guid intentId, Guid turnId, CancellationToken ct) =>
            inner.RenewAsync(pluginTypeId, intentId, turnId, ct);

        public Task<bool> ReleaseAsync(
            string pluginTypeId, Guid intentId, Guid turnId, string replicaId, TurnOutcome outcome, string reason, Guid newHaltId, CancellationToken ct) =>
            inner.ReleaseAsync(pluginTypeId, intentId, turnId, replicaId, outcome, reason, newHaltId, ct);

        public async Task<Guid?> RecordFaultsAsync(
            string pluginTypeId, Guid intentId, Guid? readHaltId, IReadOnlyDictionary<string, RollFaultEntry> faults,
            Guid haltId, string reason, string replicaId, CancellationToken ct)
        {
            if (RecordThrows is { } ex)
            {
                throw ex;
            }

            if (BeforeRecord is { } race)
            {
                BeforeRecord = null;
                await race();
            }

            return await inner.RecordFaultsAsync(pluginTypeId, intentId, readHaltId, faults, haltId, reason, replicaId, ct);
        }

        public Task<bool> RetryAsync(string pluginTypeId, Guid intentId, Guid shownHaltId, string actor, CancellationToken ct) =>
            inner.RetryAsync(pluginTypeId, intentId, shownHaltId, actor, ct);

        public Task<bool> GiveUpAsync(string pluginTypeId, Guid intentId, string actor, CancellationToken ct) =>
            inner.GiveUpAsync(pluginTypeId, intentId, actor, ct);
    }

    private sealed class FakeCoordinator : IModuleSwapCoordinator
    {
        private readonly Dictionary<(string Replica, string Type, Guid Incarnation), ReplicaTypeReport> _reports = new();

        public List<(string SourceKey, string Type, string Version)> Commits { get; } = [];

        public Exception? CommitThrows { get; set; }

        public Exception? ReadThrows { get; set; }

        public int Nudges { get; private set; }

        public void Put(ReplicaTypeReport report) =>
            _reports[(report.ReplicaId, report.PluginTypeId.ToLowerInvariant(), report.Incarnation)] = report;

        public void Clear() => _reports.Clear();

        public Task CommitAsync(string sourceKey, string pluginTypeId, string targetVersion, CancellationToken cancellationToken)
        {
            Commits.Add((sourceKey, pluginTypeId, targetVersion));
            return CommitThrows is { } ex ? Task.FromException(ex) : Task.CompletedTask;
        }

        public ReplicaTypeReport? ReadReport(string replicaId, string pluginTypeId, Guid censusIncarnation) =>
            ReadThrows is { } ex ? throw ex
                : _reports.GetValueOrDefault((replicaId, pluginTypeId.ToLowerInvariant(), censusIncarnation));

        public List<string[]> Retained { get; } = [];

        public void RetainReports(IReadOnlyCollection<string> liveReplicaIds, TimeSpan liveness) => Retained.Add([.. liveReplicaIds]);

        public Task RequestFleetReAnnounceAsync(CancellationToken cancellationToken)
        {
            Nudges++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCensus : IPluginRollCensus
    {
        public IReadOnlyList<RollCensusMember> Members { get; set; } = [];

        public Exception? Throws { get; set; }

        public Task<IReadOnlyList<RollCensusMember>> ReadAsync(CancellationToken cancellationToken = default)
        {
            return Throws is { } ex ? Task.FromException<IReadOnlyList<RollCensusMember>>(ex) : Task.FromResult(Members);
        }
    }

    private sealed class RecordingPublisher : IPluginInstallPublisher
    {
        public List<PluginInstallEvent> Turns { get; } = [];

        public int Attempts { get; private set; }

        public Exception? FailNext { get; set; }

        public Task PublishAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken)
        {
            Attempts++;
            if (FailNext is { } ex)
            {
                FailNext = null;
                return Task.FromException(ex);
            }

            Turns.Add(installEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingQueue : IPluginRollLocalTurnQueue
    {
        public List<PluginInstallEvent> Turns { get; } = [];

        public bool TryEnqueue(PluginInstallEvent turn)
        {
            Turns.Add(turn);
            return true;
        }
    }

    private sealed class Clock(DateTimeOffset now) : IWorkloadClock
    {
        public DateTimeOffset UtcNow { get; private set; } = now;

        public void Advance(TimeSpan by) => UtcNow += by;
    }

    private sealed class RecordingDiagnostics : IWorkloadDiagnosticsSinkFactory, IPluginRollAlertClearer
    {
        public List<(Guid Instance, string Code)> Raised { get; } = [];

        public List<WorkloadDiagnostic> Diagnostics { get; } = [];

        public List<(Guid Instance, string Code)> Cleared { get; } = [];

        public List<Guid> ClearedIntentIds { get; } = [];

        public Task ClearRollAsync(Guid instanceId, string code, Guid intentId, CancellationToken cancellationToken)
        {
            Cleared.Add((instanceId, code));
            ClearedIntentIds.Add(intentId);
            return Task.CompletedTask;
        }

        public IWorkloadDiagnosticsSink Create(Guid instanceId) => new Sink(this, instanceId);

        public void Prune(IEnumerable<Guid> liveInstanceIds)
        {
        }

        private sealed class Sink(RecordingDiagnostics owner, Guid instanceId) : IWorkloadDiagnosticsSink
        {
            public Task RaiseAsync(WorkloadDiagnostic diagnostic, CancellationToken cancellationToken = default)
            {
                owner.Raised.Add((instanceId, diagnostic.Code));
                owner.Diagnostics.Add(diagnostic);
                return Task.CompletedTask;
            }

            public Task ClearAsync(string code, CancellationToken cancellationToken = default)
            {
                return Task.CompletedTask;
            }
        }
    }
}
