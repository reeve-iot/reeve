using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests.Onboarding;

public class OnboardingSessionCancelTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Instance = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset T0 = new(2026, 7, 25, 12, 0, 0, TimeSpan.Zero);

    private static OnboardingSession NewPending() =>
        OnboardingSession.Create("sess-1", Owner, "matter", Instance, T0);

    private static OnboardingSession NewCommissioning()
    {
        var session = NewPending();
        session.BeginCommissioning(T0.AddSeconds(1));
        return session;
    }

    private static OnboardingSession NewSucceeded()
    {
        var session = NewCommissioning();
        session.RecordCommissionedNode("0xNODE", T0.AddSeconds(2));
        session.Succeed("device-1", T0.AddSeconds(3));
        return session;
    }

    private static OnboardingSession NewFailed(OnboardingFailureKind kind)
    {
        var session = NewPending();
        session.Fail(kind, "seeded failure", T0.AddSeconds(1));
        return session;
    }

    [Fact]
    public void Cancel_moves_a_pending_session_to_cancelled_and_completes_it()
    {
        var session = NewPending();
        var versionBefore = session.Version;
        var cancelledAt = T0.AddMinutes(3);

        session.Cancel(cancelledAt);

        session.Status.Should().Be(OnboardingSessionStatus.Cancelled);
        session.IsTerminal.Should().BeTrue("a cancelled session must never transition again");
        session.CompletedAtUtc.Should().Be(cancelledAt, "Cancel reuses CompletedAtUtc as the retention anchor (no new column)");
        session.LastActivityAtUtc.Should().Be(cancelledAt);
        session.Version.Should().Be(versionBefore + 1, "every transition bumps the optimistic-concurrency token");
    }

    [Fact]
    public void Cancel_is_not_a_failure()
    {
        var session = NewPending();

        session.Cancel(T0.AddMinutes(1));

        session.FailureKind.Should().Be(OnboardingFailureKind.None,
            "the user stopping a search is not an error condition — no failure kind, no reason");
        session.FailureReason.Should().BeNull();
        session.NodeId.Should().BeNull();
        session.DeviceRef.Should().BeNull();
    }

    [Fact]
    public void Cancel_is_refused_from_commissioning()
    {
        var session = NewCommissioning();

        var act = () => session.Cancel(T0.AddMinutes(1));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*requires status Pending*Commissioning*");
        session.Status.Should().Be(OnboardingSessionStatus.Commissioning, "a refused cancel must not mutate the row");
        session.CompletedAtUtc.Should().BeNull();
    }

    [Theory]
    [InlineData(OnboardingSessionStatus.Succeeded)]
    [InlineData(OnboardingSessionStatus.Failed)]
    public void Cancel_is_refused_from_a_terminal_state(OnboardingSessionStatus terminal)
    {
        var session = terminal == OnboardingSessionStatus.Succeeded
            ? NewSucceeded()
            : NewFailed(OnboardingFailureKind.Terminal);
        var completedBefore = session.CompletedAtUtc;
        var versionBefore = session.Version;

        var act = () => session.Cancel(T0.AddHours(1));

        act.Should().Throw<InvalidOperationException>();
        session.Status.Should().Be(terminal, "a terminal session is never re-transitioned");
        session.CompletedAtUtc.Should().Be(completedBefore);
        session.Version.Should().Be(versionBefore);
    }

    [Fact]
    public void Cancel_is_refused_from_a_retryable_failure_too()
    {
        var session = NewFailed(OnboardingFailureKind.Retryable);

        var act = () => session.Cancel(T0.AddMinutes(5));

        act.Should().Throw<InvalidOperationException>();
        session.Status.Should().Be(OnboardingSessionStatus.Failed);
        session.FailureKind.Should().Be(OnboardingFailureKind.Retryable);
    }

    [Fact]
    public void Cancel_is_not_idempotent_a_second_cancel_is_refused()
    {
        var session = NewPending();
        session.Cancel(T0.AddMinutes(1));
        var versionAfterFirst = session.Version;

        var act = () => session.Cancel(T0.AddMinutes(2));

        act.Should().Throw<InvalidOperationException>();
        session.Version.Should().Be(versionAfterFirst);
    }

    [Fact]
    public void A_cancelled_session_cannot_be_failed_or_reopened_afterwards()
    {
        var session = NewPending();
        session.Cancel(T0.AddMinutes(1));

        session.Fail(OnboardingFailureKind.Terminal, "swept", T0.AddHours(30));
        session.Status.Should().Be(OnboardingSessionStatus.Cancelled);
        session.FailureKind.Should().Be(OnboardingFailureKind.None);

        var reopen = () => session.ReopenForRetry(T0.AddHours(30));
        reopen.Should().Throw<InvalidOperationException>();
        session.Status.Should().Be(OnboardingSessionStatus.Cancelled);
    }

    [Fact]
    public void Touch_does_not_revive_a_cancelled_session()
    {
        var session = NewPending();
        session.Cancel(T0.AddMinutes(1));
        var versionAfterCancel = session.Version;

        session.Touch(T0.AddMinutes(2));

        session.Status.Should().Be(OnboardingSessionStatus.Cancelled);
        session.LastActivityAtUtc.Should().Be(T0.AddMinutes(1), "Touch is a no-op once past Pending");
        session.Version.Should().Be(versionAfterCancel);
    }

    [Fact]
    public void Cancelled_is_appended_last_so_the_existing_ordinals_are_unchanged()
    {
        ((int)OnboardingSessionStatus.Pending).Should().Be(0);
        ((int)OnboardingSessionStatus.Commissioning).Should().Be(1);
        ((int)OnboardingSessionStatus.Succeeded).Should().Be(2);
        ((int)OnboardingSessionStatus.Failed).Should().Be(3);
        ((int)OnboardingSessionStatus.Cancelled).Should().Be(4, "new members are appended LAST");

        Enum.GetValues<OnboardingSessionStatus>().Cast<int>().Max()
            .Should().Be((int)OnboardingSessionStatus.Cancelled, "Cancelled must be the highest ordinal");
    }

    [Fact]
    public void Cancelled_prints_as_its_string_name_in_the_entity_string_form()
    {
        var session = NewPending();
        session.Cancel(T0.AddMinutes(1));

        session.Status.ToString().Should().Be("Cancelled");
        session.ToString().Should().Contain("Status = Cancelled");
    }
}
