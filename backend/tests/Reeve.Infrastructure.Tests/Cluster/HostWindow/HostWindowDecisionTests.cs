using AwesomeAssertions;
using Reeve.Infrastructure.Cluster.HostWindow;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.HostWindow;

public sealed class HostWindowDecisionTests
{
    private const string Own = "8.1.0+100";

    private static WindowMember Member(string version, string state = "active", string id = "a-0") => new(id, version, state);

    [Fact]
    public void No_member_admits_in_either_window()
    {
        HostWindowDecision.Decide([], Own, rollFrom: null).Admitted.Should().BeTrue();
        HostWindowDecision.Decide([], Own, rollFrom: "8.0.0").Admitted.Should().BeTrue();
    }

    [Theory]
    [InlineData("active")]
    [InlineData("joining")]
    [InlineData("draining")]
    [InlineData("fenced")]
    public void The_exact_window_admits_a_member_of_the_same_build_in_any_state(string state)
        => HostWindowDecision.Decide([Member(Own, state)], Own, rollFrom: null).Admitted.Should().BeTrue();

    [Theory]
    [InlineData("active")]
    [InlineData("joining")]
    [InlineData("draining")]
    [InlineData("fenced")]
    public void The_exact_window_refuses_a_member_of_another_build_in_any_state(string state)
        => HostWindowDecision.Decide([Member("8.0.0+90", state)], Own, rollFrom: null).Admitted.Should().BeFalse();

    [Theory]
    [InlineData("8.1.0")]
    [InlineData("8.1.0+101")]
    [InlineData("8.1.1+100")]
    [InlineData("9.0.0")]
    [InlineData("not-a-version")]
    public void The_exact_window_is_the_identical_informational_version_and_nothing_else(string other)
        => HostWindowDecision.Decide([Member(other)], Own, rollFrom: null).Admitted.Should().BeFalse();

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void A_blank_roll_from_is_the_exact_window(string rollFrom)
    {
        HostWindowDecision.Decide([Member("8.1.0+101")], Own, rollFrom).Admitted.Should().BeFalse();
        HostWindowDecision.Decide([Member(Own)], Own, rollFrom).Admitted.Should().BeTrue();
    }

    [Theory]
    [InlineData("8.0.0", true)]
    [InlineData("8.0.0+rc.2", true)]
    [InlineData("8.0.1", true)]
    [InlineData("8.1.0+99", true)]
    [InlineData("9.4.0", true)]
    [InlineData("7.9.9", false)]
    [InlineData("7.9.9+500", false)]
    [InlineData("8.0.0-rc.1", false)]
    [InlineData("0.0.0", false)]
    [InlineData("garbage", false)]
    public void The_roll_from_window_admits_a_member_at_or_above_it_by_precedence(string member, bool admitted)
        => HostWindowDecision.Decide([Member(member)], Own, rollFrom: "8.0.0").Admitted.Should().Be(admitted);

    [Theory]
    [InlineData("active")]
    [InlineData("joining")]
    [InlineData("draining")]
    [InlineData("fenced")]
    public void The_roll_from_window_counts_a_member_below_it_in_any_state(string state)
        => HostWindowDecision.Decide([Member("7.0.0", state)], Own, rollFrom: "8.0.0").Admitted.Should().BeFalse();

    [Theory]
    [InlineData("8.0.9", false)]
    [InlineData("8.1.0", true)]
    [InlineData("8.1.0+99", true)]
    public void A_roll_from_equal_to_the_own_core_is_a_full_stop_against_every_earlier_release(string member, bool admitted)
        => HostWindowDecision.Decide([Member(member)], Own, rollFrom: "8.1.0").Admitted.Should().Be(admitted);

    [Fact]
    public void One_member_outside_the_window_refuses_beside_members_inside_it()
        => HostWindowDecision.Decide([Member("8.0.0", id: "a-0"), Member("7.0.0", id: "a-1")], Own, "8.0.0").Admitted.Should().BeFalse();

    [Fact]
    public void The_exact_window_reason_names_the_member_its_version_and_the_window()
    {
        var verdict = HostWindowDecision.Decide([Member("8.0.0+90", "draining", "backend-2")], Own, rollFrom: null);

        verdict.Reason.Should().Contain("backend-2").And.Contain("8.0.0+90").And.Contain(Own).And.Contain("draining");
    }

    [Fact]
    public void The_roll_from_reason_names_the_member_its_version_and_where_the_window_starts()
    {
        var verdict = HostWindowDecision.Decide([Member("7.0.0", "active", "backend-1")], Own, rollFrom: "8.0.0");

        verdict.Reason.Should().Contain("backend-1").And.Contain("7.0.0").And.Contain("8.0.0");
    }

    [Fact]
    public void Several_offenders_are_named_by_the_first_replica_id_and_counted()
    {
        var verdict = HostWindowDecision.Decide(
            [Member("7.0.0", id: "b-2"), Member("7.1.0", id: "b-0"), Member("8.0.0", id: "b-1")], Own, rollFrom: "8.0.0");

        verdict.Reason.Should().Contain("b-0").And.Contain("1 more");
        verdict.Reason.Should().NotContain("b-1");
    }

    [Fact]
    public void An_admitted_verdict_carries_no_reason()
        => HostWindowDecision.Decide([Member(Own)], Own, rollFrom: null).Reason.Should().BeNull();

    [Theory]
    [InlineData("8")]
    [InlineData("8.0")]
    [InlineData("8.0.0-rc.1")]
    [InlineData("v8.0.0")]
    [InlineData("eight")]
    [InlineData("08.0.0")]
    [InlineData("8.00.0")]
    public void A_roll_from_that_is_not_a_plain_core_is_a_misconfiguration_not_a_refusal(string rollFrom)
    {
        var decide = () => HostWindowDecision.Decide([Member("8.0.0")], Own, rollFrom);

        decide.Should().Throw<ArgumentException>().WithMessage($"*{rollFrom}*");
    }
}
