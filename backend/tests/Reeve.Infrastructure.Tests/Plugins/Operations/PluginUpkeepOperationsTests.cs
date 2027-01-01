using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Operations;

public sealed class PluginUpkeepOperationsTests : IDisposable
{
    private const string TypeId = "acme.agent";
    private const string FromVersion = "1.0.0";
    private const string ToVersion = "2.0.0";
    private static readonly ReplicaInfo Upkeeper = new("replica-2", "test", "127.0.0.2", DateTimeOffset.UnixEpoch);
    private static readonly ReplicaInfo Installer = new("replica-1", "test", "127.0.0.1", DateTimeOffset.UnixEpoch);
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddMinutes(1);

    private readonly InMemoryPluginOperations operations = new();
    private readonly FakeBackendReplicas replicas = new("replica-2");
    private readonly FakeTimeProvider time = new(Start.AddMinutes(5));
    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly IWorkloadConsentEnforcer enforcer = Substitute.For<IWorkloadConsentEnforcer>();
    private readonly ServiceProvider services;
    private readonly List<Guid> intents = [];

    public PluginUpkeepOperationsTests()
    {
        updates.IntentsAsync(default!, default).ReturnsForAnyArgs([]);
        services = new ServiceCollection()
            .AddSingleton(updates)
            .AddSingleton(new PluginConsentRefresh(enforcer, Substitute.For<IClusterBus>(), NullLogger.Instance))
            .BuildServiceProvider();
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task An_install_of_a_replica_that_is_gone_ends_as_interrupted_and_the_type_is_free()
    {
        await BeginAsync(PluginOperationKind.Update);
        replicas.Active = [Upkeeper];

        await LookTwiceAsync();

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Phase.Should().Be(PluginOperationPhase.Failed);
        ended.Outcome.Should().Be(PluginOperationOutcome.Interrupted);
        ended.ReasonCode.Should().Be("interrupted");
        ended.Reason.Should().Be("This operation was interrupted before it ended. Nothing is half installed. Start it again.");
        await BeginAsync(PluginOperationKind.Update);
    }

    [Fact]
    public async Task An_install_of_a_replica_that_restarted_under_its_name_ends_as_interrupted()
    {
        await BeginAsync(PluginOperationKind.Install);
        replicas.Active = [Upkeeper, Installer with { StartedAt = DateTimeOffset.UnixEpoch.AddSeconds(30) }];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.ReasonCode.Should().Be("interrupted");
    }

    [Fact]
    public async Task An_interrupted_uninstall_says_to_uninstall_again()
    {
        await BeginAsync(PluginOperationKind.Uninstall);
        replicas.Active = [Upkeeper];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.Reason.Should().Be("This operation was interrupted before it ended. If the plugin is still listed, uninstall it again.");
    }

    [Fact]
    public async Task An_install_committed_by_a_replica_that_is_gone_ends_as_done()
    {
        var operation = await BeginAsync(PluginOperationKind.Update);
        operation.EnterPool(Start);
        operation.Commit(Start);
        replicas.Active = [Upkeeper];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.Phase.Should().Be(PluginOperationPhase.Done);
    }

    [Fact]
    public async Task An_install_of_a_living_replica_is_left_alone()
    {
        await BeginAsync(PluginOperationKind.Update);
        replicas.Active = [Upkeeper, Installer];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task An_install_of_a_replica_that_shows_up_at_the_second_look_is_left_alone()
    {
        await BeginAsync(PluginOperationKind.Install);
        var upkeep = Upkeep();
        replicas.Active = [Upkeeper];
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        replicas.Active = [Upkeeper, Installer];

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task Nothing_is_judged_before_this_replica_sees_itself()
    {
        await BeginAsync(PluginOperationKind.Install);
        replicas.Active = [];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_committed_container_update_with_every_update_completed_ends_as_done()
    {
        var operation = await RolloutAsync();
        operation.Commit(Start);
        IntentsAre((WorkloadUpdateOutcome.Completed, null));

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.Outcome.Should().Be(PluginOperationOutcome.Completed);
        await enforcer.DidNotReceiveWithAnyArgs().EnforceModuleAsync(default!, default);
    }

    [Theory]
    [InlineData("Two instances stayed unhealthy.", "The new version runs, but the last step of its update failed. Two instances stayed unhealthy.")]
    [InlineData(null, "The new version runs, but the last step of its update failed.")]
    public async Task A_failed_last_step_of_a_committed_update_says_that_the_new_version_runs(string? detail, string reason)
    {
        var operation = await RolloutAsync();
        operation.Commit(Start);
        IntentsAre((WorkloadUpdateOutcome.RollbackFailed, detail));

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Outcome.Should().Be(PluginOperationOutcome.LastStepFailed);
        ended.ReasonCode.Should().Be("update_last_step_failed");
        ended.Reason.Should().Be(reason);
    }

    [Theory]
    [InlineData(WorkloadUpdateOutcome.RolledBack, PluginOperationOutcome.RolledBack, "update_rolled_back")]
    [InlineData(WorkloadUpdateOutcome.RollbackFailed, PluginOperationOutcome.RollbackFailed, "update_rollback_failed")]
    public async Task An_uncommitted_update_that_failed_ends_the_operation_and_refreshes_the_consent(
        WorkloadUpdateOutcome intent, PluginOperationOutcome outcome, string code)
    {
        await RolloutAsync();
        IntentsAre((intent, "The new container never became healthy."));

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Outcome.Should().Be(outcome);
        ended.ReasonCode.Should().Be(code);
        ended.Reason.Should().Be("The new container never became healthy.");
        ended.Candidate.Should().BeNull();
        await enforcer.Received(1).EnforceModuleAsync(TypeId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_the_operator_abandoned_ends_as_abandoned()
    {
        var operation = await RolloutAsync();
        await operations.RequestAbandonAsync(operation.WorkloadUpdateIntentId!.Value, TestContext.Current.CancellationToken);
        IntentsAre((WorkloadUpdateOutcome.RolledBack, null));

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Outcome.Should().Be(PluginOperationOutcome.Abandoned);
        ended.ReasonCode.Should().Be("update_abandoned");
    }

    [Fact]
    public async Task A_failure_of_one_of_two_instances_says_how_many_failed()
    {
        await RolloutAsync(members: 2);
        IntentsAre((WorkloadUpdateOutcome.Completed, null), (WorkloadUpdateOutcome.RolledBack, "Boom."));

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.Reason.Should().Be("1 of 2 instances: Boom.");
    }

    [Fact]
    public async Task The_worst_of_the_instances_decides_how_the_update_ended_and_why()
    {
        await RolloutAsync(members: 2);
        IntentsAre((WorkloadUpdateOutcome.RolledBack, "Rolled back."), (WorkloadUpdateOutcome.RollbackFailed, "Stuck."));

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Outcome.Should().Be(PluginOperationOutcome.RollbackFailed);
        ended.Reason.Should().Be("2 of 2 instances: Stuck. Rolled back.");
    }

    [Fact]
    public async Task A_rollout_with_an_update_still_running_keeps_the_operation_open()
    {
        await RolloutAsync(members: 2);
        IntentsAre((WorkloadUpdateOutcome.Completed, null), (WorkloadUpdateOutcome.InProgress, null));
        replicas.Active = [Upkeeper];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task The_reason_of_a_failed_rollout_names_the_error_of_every_instance_that_did_not_complete()
    {
        await RolloutAsync(members: 3);
        const string cohort = "The update is rolling back because another instance failed.";
        const string cause = "The container exited with code 1.";
        IntentsAre(
            (WorkloadUpdateOutcome.RolledBack, cohort),
            (WorkloadUpdateOutcome.RolledBack, cause),
            (WorkloadUpdateOutcome.RolledBack, cohort));

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.Reason.Should().Be($"3 of 3 instances: {cohort} {cause}");
    }

    [Fact]
    public async Task A_rollout_without_intents_waits_for_a_living_installer()
    {
        await RolloutAsync();
        replicas.Active = [Upkeeper, Installer];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_rollout_without_intents_of_a_living_installer_ends_as_interrupted_after_the_install_deadline()
    {
        var rollout = await RolloutAsync();
        replicas.Active = [Upkeeper, Installer];
        var upkeep = Upkeep();
        time.SetUtcNow(rollout.ChangedUtc + PluginReleaseInstaller.Deadline);

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();

        time.Advance(TimeSpan.FromSeconds(1));
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.Outcome.Should().Be(PluginOperationOutcome.Interrupted);
        await enforcer.Received(1).EnforceModuleAsync(TypeId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_deadline_of_a_rollout_without_intents_runs_from_the_stored_candidate_not_from_the_start_of_the_install()
    {
        var stored = Start + PluginReleaseInstaller.Deadline - TimeSpan.FromSeconds(1);
        await RolloutAsync(storedAt: stored);
        replicas.Active = [Upkeeper, Installer];
        var upkeep = Upkeep();
        time.SetUtcNow(stored + PluginReleaseInstaller.Deadline);

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();

        time.Advance(TimeSpan.FromSeconds(1));
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.Outcome.Should().Be(PluginOperationOutcome.Interrupted);
    }

    [Fact]
    public async Task A_rollout_without_intents_of_a_lost_installer_ends_as_interrupted()
    {
        await RolloutAsync();
        replicas.Active = [Upkeeper];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.Outcome.Should().Be(PluginOperationOutcome.Interrupted);
        await enforcer.Received(1).EnforceModuleAsync(TypeId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_operation_its_replica_ended_first_does_not_stop_the_others()
    {
        var first = Row("acme.first");
        var second = Row("acme.second");
        var racing = Substitute.For<IPluginOperations>();
        racing.OpenAsync(Arg.Any<CancellationToken>()).Returns([first, second]);
        racing.ConcludeAsync(first, Arg.Any<PluginOperationOutcome>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new PluginOperationEndedException()));
        replicas.Active = [Upkeeper];
        var upkeep = Upkeep(racing, new SettableConfigView<UpkeepState>(UpkeepStates.Of(operationsOpen: true)));

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        await racing.Received(1).ConcludeAsync(
            second, PluginOperationOutcome.Interrupted, "interrupted", Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Nothing_is_read_while_the_state_is_not_loaded_or_holds_nothing_open()
    {
        var idle = Substitute.For<IPluginOperations>();
        var view = new SettableConfigView<UpkeepState>();
        var upkeep = Upkeep(idle, view);

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        view.Set(UpkeepStates.Of());
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        idle.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_operation_seen_orphaned_before_an_idle_look_needs_two_new_looks()
    {
        var row = Row("acme.first");
        var store = Substitute.For<IPluginOperations>();
        store.OpenAsync(Arg.Any<CancellationToken>()).Returns([row]);
        var view = new SettableConfigView<UpkeepState>(UpkeepStates.Of(operationsOpen: true));
        var upkeep = Upkeep(store, view);
        replicas.Active = [Upkeeper];

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        view.Set(UpkeepStates.Of());
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        view.Set(UpkeepStates.Of(operationsOpen: true));
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        await store.DidNotReceiveWithAnyArgs().ConcludeAsync(default!, default, default, default, default);
    }

    private PluginUpkeepOperations Upkeep(IPluginOperations? over = null, IConfigView<UpkeepState>? view = null) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), over ?? operations, replicas,
            view ?? new ComputedConfigView<UpkeepState>(Stored), time, NullLogger<PluginUpkeepOperations>.Instance);

    private UpkeepState Stored() =>
        UpkeepStates.Of(operationsOpen: operations.All.Any(operation => operation.FinishedUtc is null));

    private async Task LookTwiceAsync()
    {
        var upkeep = Upkeep();
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
    }

    private Task<PluginOperation> BeginAsync(PluginOperationKind kind) =>
        operations.BeginAsync(
            new PluginOperationStart(
                kind, TypeId, Guid.NewGuid(), kind == PluginOperationKind.Install ? null : FromVersion,
                kind == PluginOperationKind.Uninstall ? null : ToVersion, Guid.Empty),
            TestContext.Current.CancellationToken);

    private async Task<PluginOperation> RolloutAsync(int members = 1, DateTimeOffset? storedAt = null)
    {
        var operation = await BeginAsync(PluginOperationKind.Update);
        operation.EnterPool(Start);
        intents.AddRange(Enumerable.Range(0, members).Select(_ => Guid.NewGuid()));
        operation.StartContainerUpdate(
            new PluginOperationCandidate(ToVersion, default, null, null, null, [], [], [], null), intents, storedAt ?? Start);
        return operation;
    }

    private void IntentsAre(params (WorkloadUpdateOutcome Outcome, string? Error)[] states) =>
        updates.IntentsAsync(default!, default).ReturnsForAnyArgs(
            [.. states.Select((state, index) => new PluginUpdateIntent(intents[index], state.Outcome, state.Error))]);

    private static PluginOperation Row(string typeId) =>
        new(PluginOperationKind.Install, typeId, Guid.NewGuid(), null, ToVersion, Guid.Empty, Installer.ReplicaId, DateTimeOffset.UnixEpoch);
}
