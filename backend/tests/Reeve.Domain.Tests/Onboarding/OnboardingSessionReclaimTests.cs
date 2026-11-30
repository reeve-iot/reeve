using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests.Onboarding;

public class OnboardingSessionReclaimTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Instance = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset T0 = new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);

    private static OnboardingSession NewCommissioning()
    {
        var session = OnboardingSession.Create("sess-1", Owner, "matter", Instance, T0);
        session.BeginCommissioning(T0.AddSeconds(1));
        return session;
    }

    private static OnboardingSession NewRacedFailure(OnboardingFailureKind kind)
    {
        var session = NewCommissioning();
        session.Fail(kind, "raced verdict", T0.AddSeconds(2));
        return session;
    }

    [Theory]
    [InlineData(OnboardingFailureKind.Retryable)]
    [InlineData(OnboardingFailureKind.Terminal)]
    public void Reclaim_reopens_a_raced_failure_and_records_the_node(OnboardingFailureKind racedKind)
    {
        var session = NewRacedFailure(racedKind);
        var versionBefore = session.Version;
        var recordedAt = T0.AddSeconds(3);

        session.ReclaimForCommissionedNode("0xNODE", recordedAt);

        session.Status.Should().Be(OnboardingSessionStatus.Commissioning,
            "the node is paired, so the session must wait for correlation rather than sit on a verdict that is now false");
        session.NodeId.Should().Be("0xNODE");
        session.NodeCommissionedAtUtc.Should().Be(recordedAt, "the correlation-wait window opens now");
        session.FailureKind.Should().Be(OnboardingFailureKind.None);
        session.FailureReason.Should().BeNull();
        session.CompletedAtUtc.Should().BeNull("the session is no longer terminal, so it holds no retention anchor");
        session.IsTerminal.Should().BeFalse();
        session.Version.Should().Be(versionBefore + 1, "every transition bumps the optimistic-concurrency token");
    }

    [Fact]
    public void Reclaim_trims_the_node_id_like_the_unraced_record()
    {
        var session = NewRacedFailure(OnboardingFailureKind.Retryable);

        session.ReclaimForCommissionedNode("  0xNODE  ", T0.AddSeconds(3));

        session.NodeId.Should().Be("0xNODE");
    }

    [Fact]
    public void Reclaim_records_the_node_normally_when_no_racer_intervened()
    {
        var session = NewCommissioning();

        session.ReclaimForCommissionedNode("0xNODE", T0.AddSeconds(3));

        session.Status.Should().Be(OnboardingSessionStatus.Commissioning);
        session.NodeId.Should().Be("0xNODE");
    }

    [Fact]
    public void Reclaim_is_idempotent_for_a_node_already_recorded()
    {
        var session = NewCommissioning();
        session.RecordCommissionedNode("0xNODE", T0.AddSeconds(2));
        var versionBefore = session.Version;

        session.ReclaimForCommissionedNode("0xNODE", T0.AddSeconds(5));

        session.NodeCommissionedAtUtc.Should().Be(T0.AddSeconds(2), "a replay must not slide the correlation window");
        session.Version.Should().Be(versionBefore, "a no-op writes nothing, so it must not burn a concurrency token");
    }

    [Fact]
    public void Reclaim_refuses_a_session_already_carrying_a_different_node()
    {
        var session = NewCommissioning();
        session.RecordCommissionedNode("0xFIRST", T0.AddSeconds(2));

        var act = () => session.ReclaimForCommissionedNode("0xSECOND", T0.AddSeconds(3));

        act.Should().Throw<InvalidOperationException>();
        session.NodeId.Should().Be("0xFIRST");
    }

    [Fact]
    public void Reclaim_refuses_a_succeeded_session_carrying_a_different_node()
    {
        var session = Succeeded();

        var act = () => session.ReclaimForCommissionedNode("0xOTHER", T0.AddSeconds(4));

        act.Should().Throw<InvalidOperationException>("a correlated success is never resurrected into commissioning");
        session.Status.Should().Be(OnboardingSessionStatus.Succeeded);
    }

    [Fact]
    public void Reclaim_refuses_a_cancelled_session()
    {
        var session = OnboardingSession.Create("sess-1", Owner, "matter", Instance, T0);
        session.Cancel(T0.AddSeconds(1));

        var act = () => session.ReclaimForCommissionedNode("0xNODE", T0.AddSeconds(2));

        act.Should().Throw<InvalidOperationException>();
        session.Status.Should().Be(OnboardingSessionStatus.Cancelled);
    }

    [Fact]
    public void Reclaim_accepts_a_row_a_retry_reopened_to_pending()
    {
        var session = NewRacedFailure(OnboardingFailureKind.Retryable);
        session.ReopenForRetry(T0.AddSeconds(3));

        session.ReclaimForCommissionedNode("0xNODE", T0.AddSeconds(4));

        session.Status.Should().Be(OnboardingSessionStatus.Commissioning);
        session.NodeId.Should().Be("0xNODE");
        session.NodeCommissionedAtUtc.Should().Be(T0.AddSeconds(4));
    }

    [Fact]
    public void Reclaim_refuses_a_fresh_pending_session()
    {
        var session = OnboardingSession.Create("sess-1", Owner, "matter", Instance, T0);

        var act = () => session.ReclaimForCommissionedNode("0xNODE", T0.AddSeconds(2));

        act.Should().Throw<InvalidOperationException>();
        session.Status.Should().Be(OnboardingSessionStatus.Pending);
    }

    [Fact]
    public void Reclaim_is_a_no_op_for_a_node_already_recorded_on_a_succeeded_session()
    {
        var session = NewCommissioning();
        session.RecordCommissionedNode("0xNODE", T0.AddSeconds(2));
        session.Succeed("device-1", T0.AddSeconds(3));
        var versionBefore = session.Version;

        session.ReclaimForCommissionedNode("0xNODE", T0.AddSeconds(4));

        session.Status.Should().Be(OnboardingSessionStatus.Succeeded);
        session.Version.Should().Be(versionBefore);
    }

    [Fact]
    public void Escalate_turns_a_retryable_failure_terminal_without_moving_the_status()
    {
        var session = NewRacedFailure(OnboardingFailureKind.Retryable);
        var versionBefore = session.Version;

        session.EscalateRetryableFailureToTerminal("do not retry", T0.AddSeconds(5));

        session.Status.Should().Be(OnboardingSessionStatus.Failed);
        session.FailureKind.Should().Be(OnboardingFailureKind.Terminal);
        session.FailureReason.Should().Contain("do not retry");
        session.Version.Should().Be(versionBefore + 1);
    }

    [Theory]
    [InlineData(OnboardingSessionStatus.Pending)]
    [InlineData(OnboardingSessionStatus.Commissioning)]
    [InlineData(OnboardingSessionStatus.Succeeded)]
    public void Escalate_ends_nothing_that_is_not_already_a_retryable_failure(OnboardingSessionStatus status)
    {
        var session = status switch
        {
            OnboardingSessionStatus.Commissioning => NewCommissioning(),
            OnboardingSessionStatus.Succeeded => Succeeded(),
            _ => OnboardingSession.Create("sess-1", Owner, "matter", Instance, T0),
        };
        var versionBefore = session.Version;

        session.EscalateRetryableFailureToTerminal("do not retry", T0.AddSeconds(5));

        session.Status.Should().Be(status);
        session.FailureKind.Should().Be(OnboardingFailureKind.None);
        session.Version.Should().Be(versionBefore);
    }

    [Fact]
    public void Escalate_leaves_an_already_terminal_failure_alone()
    {
        var session = NewRacedFailure(OnboardingFailureKind.Terminal);
        var versionBefore = session.Version;

        session.EscalateRetryableFailureToTerminal("do not retry", T0.AddSeconds(5));

        session.FailureReason.Should().Be("raced verdict", "the first terminal verdict stays authoritative");
        session.Version.Should().Be(versionBefore);
    }

    private static OnboardingSession Succeeded()
    {
        var session = NewCommissioning();
        session.RecordCommissionedNode("0xNODE", T0.AddSeconds(2));
        session.Succeed("device-1", T0.AddSeconds(3));
        return session;
    }

    [Fact]
    public void Reclaim_refuses_a_session_that_never_began_commissioning()
    {
        var session = OnboardingSession.Create("sess-1", Owner, "matter", Instance, T0);
        session.Fail(OnboardingFailureKind.Terminal, "abandoned", T0.AddSeconds(1));

        var act = () => session.ReclaimForCommissionedNode("0xNODE", T0.AddSeconds(2));

        act.Should().Throw<InvalidOperationException>();
        session.Status.Should().Be(OnboardingSessionStatus.Failed);
    }

    [Fact]
    public void Reclaim_refuses_a_blank_node_id()
    {
        var session = NewRacedFailure(OnboardingFailureKind.Retryable);

        var act = () => session.ReclaimForCommissionedNode("   ", T0.AddSeconds(3));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Fail_still_ends_a_commissioning_session_for_the_timeout_sweeps()
    {
        var session = NewCommissioning();

        session.Fail(OnboardingFailureKind.Retryable, "the adapter did not report a node in time", T0.AddMinutes(6));

        session.Status.Should().Be(OnboardingSessionStatus.Failed);
        session.FailureKind.Should().Be(OnboardingFailureKind.Retryable);
    }
}
