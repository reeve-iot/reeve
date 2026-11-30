using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using static Reeve.Infrastructure.Tests.Cluster.ReplicaRunningTests;

namespace Reeve.Infrastructure.Tests.Cluster.Ask;

public sealed class ReplicaRelayOutcomesTests
{
    private static readonly ReplicaProcess Local = new("a", Guid.NewGuid());

    [Fact]
    public void An_earlier_process_of_this_replica_is_gone_without_a_roster_read() =>
        ReplicaRelayOutcomes.BeforeRoster(Local, new ReplicaProcess("a", Guid.NewGuid()))
            .Should().BeOfType<ReplicaRelayOutcome.TargetGone>();

    [Fact]
    public void A_process_of_another_replica_needs_the_roster() =>
        ReplicaRelayOutcomes.BeforeRoster(Local, new ReplicaProcess("b", Local.ProcessId)).Should().BeNull();

    [Fact]
    public void A_roster_that_could_not_be_read_is_not_taken_and_never_adopts() =>
        ReplicaRelayOutcomes.FromRoster(null, "b").Should().BeOfType<ReplicaRelayOutcome.NotTaken>();

    [Theory]
    [InlineData("draining", true)]
    [InlineData("active", false)]
    [InlineData("joining", false)]
    public void A_target_that_is_not_running_is_gone_without_an_ask(string state, bool leaseValid) =>
        ReplicaRelayOutcomes.FromRoster(Roster(Member("b", state, leaseValid)), "b")
            .Should().BeOfType<ReplicaRelayOutcome.TargetGone>();

    [Fact]
    public void A_target_with_no_row_is_gone_without_an_ask() =>
        ReplicaRelayOutcomes.FromRoster(Roster(Member("c", "active", true)), "b")
            .Should().BeOfType<ReplicaRelayOutcome.TargetGone>();

    [Theory]
    [InlineData("active", true)]
    [InlineData("joining", true)]
    [InlineData("fenced", false)]
    public void A_running_target_is_asked(string state, bool leaseValid) =>
        ReplicaRelayOutcomes.FromRoster(Roster(Member("b", state, leaseValid)), "b").Should().BeNull();

    [Fact]
    public void A_target_fenced_for_long_is_still_asked_and_not_gone() =>
        ReplicaRelayOutcomes.FromRoster(Roster(Member("b", "fenced", false) with { LeaseExpiresAt = DateTimeOffset.UnixEpoch.AddDays(-3) }), "b")
            .Should().BeNull();

    [Fact]
    public void An_ok_answer_carries_its_body() =>
        ReplicaRelayOutcomes.FromAsk(Answered(), Answer(ReplicaRelayStatus.Ok, "reply"))
            .Should().Be(new ReplicaRelayOutcome.Answered("reply"));

    [Fact]
    public void An_ok_answer_without_a_body_answers_empty() =>
        ReplicaRelayOutcomes.FromAsk(Answered(), Answer(ReplicaRelayStatus.Ok, null))
            .Should().Be(new ReplicaRelayOutcome.Answered(string.Empty));

    [Fact]
    public void A_gone_answer_is_target_gone() =>
        ReplicaRelayOutcomes.FromAsk(Answered(), Answer(ReplicaRelayStatus.Gone, null))
            .Should().BeOfType<ReplicaRelayOutcome.TargetGone>();

    [Fact]
    public void A_busy_answer_is_not_taken() =>
        ReplicaRelayOutcomes.FromAsk(Answered(), Answer(ReplicaRelayStatus.Busy, null))
            .Should().BeOfType<ReplicaRelayOutcome.NotTaken>();

    [Fact]
    public void A_failed_answer_is_failed() =>
        ReplicaRelayOutcomes.FromAsk(Answered(), Answer(ReplicaRelayStatus.Failed, null))
            .Should().BeOfType<ReplicaRelayOutcome.Failed>();

    [Fact]
    public void An_answer_that_did_not_open_is_failed() =>
        ReplicaRelayOutcomes.FromAsk(Answered(), null).Should().BeOfType<ReplicaRelayOutcome.Failed>();

    [Fact]
    public void A_library_error_is_failed_whatever_the_answer() =>
        ReplicaRelayOutcomes.FromAsk(AskResult.AnsweredWithError("boom"), Answer(ReplicaRelayStatus.Ok, "reply"))
            .Should().BeOfType<ReplicaRelayOutcome.Failed>();

    [Fact]
    public void Not_taken_and_no_owner_are_not_taken()
    {
        ReplicaRelayOutcomes.FromAsk(AskResult.NotTaken, null).Should().BeOfType<ReplicaRelayOutcome.NotTaken>();
        ReplicaRelayOutcomes.FromAsk(AskResult.NoOwner, null).Should().BeOfType<ReplicaRelayOutcome.NotTaken>();
    }

    [Fact]
    public void Taken_unanswered_and_owner_lost_are_no_answer()
    {
        ReplicaRelayOutcomes.FromAsk(AskResult.TakenUnanswered, null).Should().BeOfType<ReplicaRelayOutcome.NoAnswer>();
        ReplicaRelayOutcomes.FromAsk(AskResult.OwnerLost, null).Should().BeOfType<ReplicaRelayOutcome.NoAnswer>();
    }

    [Fact]
    public void Only_an_answered_ask_reads_the_answer() =>
        ReplicaRelayOutcomes.FromAsk(AskResult.NotTaken, Answer(ReplicaRelayStatus.Gone, null))
            .Should().BeOfType<ReplicaRelayOutcome.NotTaken>();

    private static AskResult Answered() => AskResult.Answered(new byte[] { 1 });

    private static ReplicaRelayAnswer Answer(ReplicaRelayStatus status, string? body) => new(Guid.NewGuid(), status, body);
}
