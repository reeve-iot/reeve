using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Debugging;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Debugging;

public sealed class WorkflowDebugSessionTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid id = Guid.NewGuid();
    private readonly Guid workflowId = Guid.NewGuid();
    private readonly Guid owner = Guid.NewGuid();

    [Fact]
    public void A_session_is_bound_by_its_start_and_cannot_be_started_again()
    {
        var session = Session();

        session.Begin(Start).Should().BeOfType<WorkflowDebugBegin.Began>();

        session.State.Should().Be(WorkflowDebugState.Bound);
        session.Describe().ExecutionId.Should().BeNull();
        session.Begin(Start).Should().Be(new WorkflowDebugBegin.Refused("Bound"));
    }

    [Fact]
    public void A_run_attaches_to_a_bound_session_once_and_gets_its_breakpoints()
    {
        var session = Session();
        session.SetBreakpoints(["a", ""], Start);
        session.Begin(Start);

        var first = session.Attach(Start).Answer;

        first.Should().BeOfType<WorkflowDebugAttach.Attached>().Which.Breakpoints.Should().Equal("a");
        session.State.Should().Be(WorkflowDebugState.Running);
        session.Describe().ExecutionId.Should().Be(id);
        session.Attach(Start).Answer.Should().BeOfType<WorkflowDebugAttach.Detached>();
        session.Attached.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_run_is_refused_by_a_session_that_was_not_started_or_ended_before_it(bool ended)
    {
        var session = Session();
        if (ended)
        {
            session.Begin(Start);
            session.End(WorkflowDebugEnding.Cancelled, Start);
        }

        session.Attach(Start).Answer.Should().BeOfType<WorkflowDebugAttach.Refused>();
    }

    [Fact]
    public void A_run_that_comes_back_during_a_pause_resumes_the_session()
    {
        var session = Paused("a");

        var effects = session.Attach(Start.AddSeconds(3)).Effects;

        session.State.Should().Be(WorkflowDebugState.Running);
        effects.Should().Equal(
            new WorkflowDebugEffect.PauseLasted(TimeSpan.FromSeconds(3)), new WorkflowDebugEffect.Resumed());
    }

    [Fact]
    public void The_pause_after_a_step_is_audited_as_a_step_from_the_held_node_by_who_stepped()
    {
        var session = Paused("a");
        var stepper = Guid.NewGuid();

        session.Release(WorkflowDebugOrder.Step, stepper, Start);
        var effects = session.Pause(Report("b"), Start);

        var audit = effects.OfType<WorkflowDebugEffect.Audited>().Should().ContainSingle().Which;
        audit.Kind.Should().Be(WorkflowAuditEventKinds.DebugStep);
        audit.ActorUserId.Should().Be(stepper);
        audit.Data.Should().BeEquivalentTo(new { sessionId = id, fromNodeId = "a", toNodeId = "b" });
    }

    [Fact]
    public void A_resume_releases_the_pause_and_the_next_pause_is_no_step()
    {
        var session = Paused("a");

        var released = session.Release(WorkflowDebugOrder.Resume, null, Start);
        var next = session.Pause(Report("b"), Start);

        released.OfType<WorkflowDebugEffect.Audited>().Should().ContainSingle()
            .Which.Kind.Should().Be(WorkflowAuditEventKinds.DebugResumed);
        next.OfType<WorkflowDebugEffect.Audited>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("Completed", false, 1, "completed")]
    [InlineData("Failed", true, 600, "failed")]
    [InlineData("Cancelled", true, 600, "killed")]
    [InlineData("Cancelled", false, 300, "abandoned")]
    [InlineData("Cancelled", false, 299, "cancelled")]
    public void A_session_reports_one_outcome_when_it_ends(
        string ending, bool killed, int afterSeconds, string outcome)
    {
        var session = Paused("a");
        if (killed)
        {
            session.RequestKill();
        }

        var first = session.End(Enum.Parse<WorkflowDebugEnding>(ending), Start.AddSeconds(afterSeconds));
        var second = session.End(WorkflowDebugEnding.Completed, Start.AddSeconds(afterSeconds));

        first.OfType<WorkflowDebugEffect.Ended>().Should().ContainSingle().Which.Outcome.Should().Be(outcome);
        first.OfType<WorkflowDebugEffect.PauseLasted>().Should().ContainSingle();
        second.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pause_closed_past_its_orphan_deadline_before_the_end_is_not_counted_as_abandoned(bool detached)
    {
        var session = Paused("a");

        if (detached)
        {
            session.Detach(Start.AddSeconds(300));
        }
        else
        {
            session.EndPause(Start.AddSeconds(300));
        }

        var effects = session.End(WorkflowDebugEnding.Cancelled, Start.AddSeconds(301));

        effects.OfType<WorkflowDebugEffect.Ended>().Single().Outcome.Should().Be(WorkflowDebugSessionOutcomes.Cancelled);
    }

    [Fact]
    public void A_session_keeps_the_newest_snapshots()
    {
        var session = Paused("0");

        for (var index = 1; index <= WorkflowDebugSession.SnapshotCapacity; index++)
        {
            session.Pause(Report($"{index}"), Start);
        }

        session.Snapshots.Should().HaveCount(WorkflowDebugSession.SnapshotCapacity);
        session.Snapshots[0].NodeId.Should().Be("1");
        session.Snapshots[^1].NodeId.Should().Be($"{WorkflowDebugSession.SnapshotCapacity}");
    }

    private WorkflowDebugSession Session() => new(id, workflowId, owner, Start);

    private WorkflowDebugSession Paused(string nodeId)
    {
        var session = Session();
        session.Begin(Start);
        session.Attach(Start);
        session.Pause(Report(nodeId), Start);
        return session;
    }

    private static WorkflowDebugPauseReport Report(string nodeId) => new(nodeId, Start, Start.AddSeconds(300), "{}");
}
