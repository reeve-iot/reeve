using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class PluginAutoUpdateSubscriptionAttemptTests
{
    private const int Max = 3;
    private static readonly DateTimeOffset Started = new(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);

    private static PluginAutoUpdateSubscription Subscription(string baseline = "6.1.0")
        => new(Guid.NewGuid(), "matter", Guid.NewGuid(), baseline,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);

    [Fact]
    public void A_staged_attempt_counts_without_moving_the_applied_version_or_the_baseline()
    {
        var sub = Subscription();

        sub.BeginAttempt("6.2.0", Started);

        sub.AutoUpdateAttempts.Should().Be(1);
        sub.AutoUpdateAttemptVersion.Should().Be("6.2.0");
        sub.BaselineVersion.Should().Be("6.1.0");
        sub.LastAppliedVersion.Should().BeNull();
    }

    [Fact]
    public void A_rollout_already_awaited_is_one_attempt_and_a_rollout_after_it_ended_is_another()
    {
        var sub = Subscription();

        sub.BeginAttempt("6.2.0", Started);
        sub.BeginAttempt("6.2.0", Started.AddMinutes(1));
        sub.EndAttempt();
        sub.BeginAttempt("6.2.0", Started.AddMinutes(10));

        sub.AutoUpdateAttempts.Should().Be(2);
        sub.AutoUpdateAttemptStartedUtc.Should().Be(Started.AddMinutes(10));
    }

    [Fact]
    public void A_newer_candidate_starts_counting_from_one()
    {
        var sub = Subscription();
        sub.BeginAttempt("6.2.0", Started);
        sub.EndAttempt();
        sub.BeginAttempt("6.2.0", Started);
        sub.EndAttempt();

        sub.BeginAttempt("6.3.0", Started);

        sub.AutoUpdateAttemptVersion.Should().Be("6.3.0");
        sub.AutoUpdateAttempts.Should().Be(1);
    }

    [Fact]
    public void Attempts_are_exhausted_for_their_own_version_only_once_the_budget_is_spent()
    {
        var sub = Subscription();
        for (var i = 0; i < Max - 1; i++)
        {
            sub.BeginAttempt("6.2.0", Started);
            sub.EndAttempt();
        }

        sub.HasExhaustedAttempts("6.2.0", Max).Should().BeFalse();

        sub.BeginAttempt("6.2.0", Started);
        sub.EndAttempt();

        sub.HasExhaustedAttempts("6.2.0", Max).Should().BeTrue();
        sub.HasExhaustedAttempts("6.3.0", Max).Should().BeFalse("a newer candidate has its own budget");
    }

    [Fact]
    public void A_failed_rollback_spends_the_whole_budget()
    {
        var sub = Subscription();
        sub.BeginAttempt("6.2.0", Started);
        sub.EndAttempt();

        sub.ExhaustAttempts(Max);

        sub.HasExhaustedAttempts("6.2.0", Max).Should().BeTrue();
    }

    [Fact]
    public void Resetting_forgets_the_version_the_count_and_the_awaited_rollout()
    {
        var sub = Subscription();
        sub.BeginAttempt("6.2.0", Started);

        sub.ResetAttempts();

        sub.AutoUpdateAttemptVersion.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
    }

    [Fact]
    public void An_install_of_the_attempted_version_clears_the_attempts_unless_a_rollout_is_awaited()
    {
        var spent = Subscription();
        spent.BeginAttempt("6.2.0", Started);
        spent.EndAttempt();
        var awaiting = Subscription();
        awaiting.BeginAttempt("6.2.0", Started);

        spent.FollowInstall("6.2.0", "6.2.0");
        awaiting.FollowInstall("6.2.0", "6.2.0");

        spent.AutoUpdateAttempts.Should().Be(0);
        spent.BaselineVersion.Should().Be("6.2.0");
        awaiting.AutoUpdateAttemptStartedUtc.Should().NotBeNull("the sweep still has to settle that rollout and audit its outcome");
    }

    [Fact]
    public void An_install_below_the_attempted_version_keeps_the_attempts()
    {
        var sub = Subscription();
        sub.BeginAttempt("6.2.0", Started);
        sub.EndAttempt();

        sub.FollowInstall("6.1.0", "6.1.0");

        sub.AutoUpdateAttempts.Should().Be(1);
    }

    [Fact]
    public void Moving_the_baseline_past_a_version_ends_that_versions_park_and_attempts()
    {
        var sub = Subscription();
        sub.BeginAttempt("6.2.0", Started);
        sub.SetPendingApproval("6.2.0", "[]", Started);

        sub.AdvanceBaselineWithoutInstall("6.2.0", Started);

        sub.BaselineVersion.Should().Be("6.2.0");
        sub.PendingApprovalVersion.Should().BeNull();
        sub.AutoUpdateAttemptVersion.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
    }

    [Fact]
    public void Moving_the_baseline_past_a_version_leaves_the_park_and_attempts_of_another_version()
    {
        var sub = Subscription();
        sub.BeginAttempt("6.3.0", Started);
        sub.SetPendingApproval("6.3.0", "[]", Started);

        sub.AdvanceBaselineWithoutInstall("6.2.0", Started);

        sub.BaselineVersion.Should().Be("6.2.0");
        sub.PendingApprovalVersion.Should().Be("6.3.0");
        sub.AutoUpdateAttemptVersion.Should().Be("6.3.0");
        sub.AutoUpdateAttempts.Should().Be(1);
    }
}
