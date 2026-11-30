using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;
using Reading = Reeve.Infrastructure.Plugins.ActivePluginUpdates.IntentReading;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ActivePluginUpdatesRolloutOutcomeTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);
    private const string AbandonReason = "Update abandoned by operator (user 7c0f) from phase HealthGate.";

    private static Reading Intent(WorkloadUpdateOutcome outcome, string? error = null, int minutes = 0)
        => new(Guid.NewGuid(), outcome, error, Now.AddMinutes(minutes), "6.1.0", "6.2.0");

    private static PluginUpdateOutcome? Sum(params Reading[] intents) => ActivePluginUpdates.Aggregate(intents);

    [Fact]
    public void No_update_on_record_is_no_outcome()
    {
        Sum().Should().BeNull();
    }

    [Fact]
    public void A_rollout_took_only_when_every_instance_committed()
    {
        Sum(Intent(WorkloadUpdateOutcome.Completed), Intent(WorkloadUpdateOutcome.Completed))!.State
            .Should().Be(PluginUpdateOutcomeState.Completed);
    }

    [Fact]
    public void One_instance_committed_and_another_rolled_back_is_a_rollback_not_a_commit()
    {
        var outcome = Sum(
            Intent(WorkloadUpdateOutcome.Completed),
            Intent(WorkloadUpdateOutcome.RolledBack, "SpecHashMismatch", minutes: 1));

        outcome!.State.Should().Be(PluginUpdateOutcomeState.RolledBack);
        outcome.Detail.Should().Contain("SpecHashMismatch").And.Contain("1 of 2");
        outcome.FromVersion.Should().Be("6.1.0");
        outcome.ToVersion.Should().Be("6.2.0");
    }

    [Fact]
    public void The_instances_settle_together_so_a_rollback_waits_for_the_instance_still_running()
    {
        Sum(Intent(WorkloadUpdateOutcome.RolledBack), Intent(WorkloadUpdateOutcome.InProgress))!.State
            .Should().Be(PluginUpdateOutcomeState.InProgress);
    }

    [Fact]
    public void A_rollback_that_could_not_finish_outweighs_the_rollbacks_that_did()
    {
        Sum(Intent(WorkloadUpdateOutcome.RolledBack), Intent(WorkloadUpdateOutcome.RollbackFailed, "could not restore"))!.State
            .Should().Be(PluginUpdateOutcomeState.RollbackFailed);
    }

    [Fact]
    public void An_abandon_whose_rollback_has_finished_is_a_decision_whichever_instance_it_was_on()
    {
        var outcome = Sum(
            Intent(WorkloadUpdateOutcome.Completed),
            Intent(WorkloadUpdateOutcome.RolledBack, AbandonReason),
            Intent(WorkloadUpdateOutcome.RolledBack, "cohort rolled back"));

        outcome!.State.Should().Be(PluginUpdateOutcomeState.Abandoned);
    }

    [Fact]
    public void An_abandon_whose_rollback_is_still_running_is_not_yet_a_decision()
    {
        Sum(Intent(WorkloadUpdateOutcome.InProgress, AbandonReason))!.State.Should().Be(PluginUpdateOutcomeState.InProgress);
    }

    [Fact]
    public void A_rollback_that_could_not_finish_outweighs_the_abandon_that_asked_for_it()
    {
        Sum(
            Intent(WorkloadUpdateOutcome.RolledBack, AbandonReason),
            Intent(WorkloadUpdateOutcome.RollbackFailed, "could not restore"))!.State
            .Should().Be(PluginUpdateOutcomeState.RollbackFailed);
    }

    [Fact]
    public void An_abandon_of_a_rollback_in_progress_is_a_failed_rollback_not_a_decision()
    {
        Sum(Intent(WorkloadUpdateOutcome.RollbackFailed, AbandonReason))!.State
            .Should().Be(PluginUpdateOutcomeState.RollbackFailed);
    }

    [Fact]
    public void An_abandon_reason_alone_on_a_committed_update_decides_nothing()
    {
        Sum(Intent(WorkloadUpdateOutcome.Completed, AbandonReason))!.State.Should().Be(PluginUpdateOutcomeState.Completed);
    }

    [Fact]
    public void An_intent_rolling_back_for_another_reason_is_not_abandoned()
    {
        var intent = WorkloadUpdateIntent.Create(Guid.NewGuid(), Guid.NewGuid(), "6.1.0", "6.2.0", Now);
        intent.Fail("SpecHashMismatch", Now);

        ActivePluginUpdates.Classify(Reading.Of(intent)).Should().Be(PluginUpdateOutcomeState.InProgress, "the gate failed it; nobody decided anything");
    }
}
