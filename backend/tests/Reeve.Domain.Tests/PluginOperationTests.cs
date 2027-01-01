using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class PluginOperationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_failed_operation_carries_its_reason_and_the_time_it_ended()
    {
        var operation = Started();

        operation.Conclude(PluginOperationOutcome.Failed, "pool_refused", "The pool refused the build.", Now.AddMinutes(1));

        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.ReasonCode.Should().Be("pool_refused");
        operation.Reason.Should().Be("The pool refused the build.");
        operation.FinishedUtc.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void A_reason_longer_than_the_column_is_cut()
    {
        var operation = Started();

        operation.Conclude(PluginOperationOutcome.Failed, "pool_refused", new string('x', PluginOperation.ReasonLength + 1), Now);

        operation.Reason.Should().HaveLength(PluginOperation.ReasonLength);
    }

    [Fact]
    public void An_ended_operation_takes_no_further_phase()
    {
        var operation = Started();
        operation.Conclude(PluginOperationOutcome.Completed, null, null, Now);

        var enter = () => operation.EnterPool(Now);

        enter.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_type_id_in_another_form_is_refused()
    {
        var create = () => new PluginOperation(PluginOperationKind.Install, "Acme.Matter", null, null, "1.0.0", Guid.NewGuid(), "replica-a", Now);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_container_update_keeps_its_candidate_until_it_is_closed()
    {
        var operation = RolledOut(out var intent);

        operation.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        operation.WorkloadUpdateIntentId.Should().Be(intent);
        operation.Candidate.Should().NotBeNull();

        operation.Conclude(PluginOperationOutcome.RolledBack, "update_rolled_back", "It failed.", Now);

        operation.Candidate.Should().BeNull();
        operation.Outcome.Should().Be(PluginOperationOutcome.RolledBack);
        operation.FinishedUtc.Should().Be(Now);
    }

    [Fact]
    public void A_committed_update_cannot_end_as_rolled_back_and_commits_once()
    {
        var operation = RolledOut(out _);
        operation.Commit(Now);

        var rollBack = () => operation.Conclude(PluginOperationOutcome.RolledBack, "update_rolled_back", "It failed.", Now);
        var commit = () => operation.Commit(Now);

        rollBack.Should().Throw<InvalidOperationException>();
        commit.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void An_uncommitted_update_cannot_end_as_completed_or_as_abandoned_without_a_request()
    {
        var operation = RolledOut(out _);

        var complete = () => operation.Conclude(PluginOperationOutcome.Completed, null, null, Now);
        var abandon = () => operation.Conclude(PluginOperationOutcome.Abandoned, "update_abandoned", "Stopped.", Now);

        complete.Should().Throw<InvalidOperationException>();
        abandon.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_committed_operation_cannot_end_as_failed()
    {
        var operation = RolledOut(out _);
        operation.Commit(Now);

        var fail = () => operation.Conclude(PluginOperationOutcome.Failed, "install_failed", "Later step failed.", Now);

        fail.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_closed_operation_cannot_be_committed()
    {
        var operation = RolledOut(out _);
        operation.Conclude(PluginOperationOutcome.Failed, "interrupted", "Interrupted.", Now);

        var commit = () => operation.Commit(Now);

        commit.Should().Throw<InvalidOperationException>();
    }

    private static PluginOperation RolledOut(out Guid intent)
    {
        intent = Guid.NewGuid();
        var operation = Started();
        operation.EnterPool(Now);
        operation.StartContainerUpdate(
            new PluginOperationCandidate("1.0.0", default, null, null, null, [], [], [], null), [intent], Now);
        return operation;
    }

    private static PluginOperation Started() =>
        new(PluginOperationKind.Install, "acme.matter", Guid.NewGuid(), null, "1.0.0", Guid.NewGuid(), "replica-a", Now);
}
