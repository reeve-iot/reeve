using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class ActivationVerdictFunctionTests
{
    private const string V = "2.0.0";
    private static readonly FaultSubject Reg = new FaultSubject.Registration("zwave");

    private static FaultSubject Inst() => new FaultSubject.Instance(Guid.NewGuid());

    private static ActivationCall RegResult(CallResult result) => new(CallKind.Registration, Reg, result);

    private static ActivationCall RegOk(string? version = V) => RegResult(new CallResult.Ok(version));

    private static ActivationCall Start(CallResult result) => new(CallKind.Start, Inst(), result);

    private static (ActivationVerdict Verdict, string? Reason) Decide(params ActivationCall[] calls) =>
        ActivationVerdictFunction.Decide(V, calls, hostFailure: null, stopping: false);

    private static (ActivationVerdict Verdict, string? Reason) DecideStopping(params ActivationCall[] calls) =>
        ActivationVerdictFunction.Decide(V, calls, hostFailure: null, stopping: true);

    [Fact]
    public void Registration_and_every_instance_ok_at_the_target_succeeds() =>
        Decide(RegOk(), Start(new CallResult.Ok(V))).Verdict.Should().Be(ActivationVerdict.Succeeded);

    [Fact]
    public void A_registration_ok_at_the_target_with_no_instance_succeeds() =>
        Decide(RegOk()).Verdict.Should().Be(ActivationVerdict.Succeeded);

    [Fact]
    public void No_registration_result_ok_at_the_target_fails_even_with_nothing_else_wrong() =>
        Decide(Start(new CallResult.Ok(V))).Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void A_registration_ok_at_another_version_fails() =>
        Decide(RegOk("1.9.0")).Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void A_failed_registration_fails() =>
        Decide(RegResult(new CallResult.Failed("kind changed", V))).Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void An_instance_ok_at_another_version_fails() =>
        Decide(RegOk(), Start(new CallResult.Ok("1.9.0"))).Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void An_instance_ok_at_no_version_fails() =>
        Decide(RegOk(), Start(new CallResult.Ok(null))).Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void A_failed_start_fails() =>
        Decide(RegOk(), Start(new CallResult.Failed("boom", V))).Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void A_failed_reload_fails() =>
        Decide(RegOk(), new ActivationCall(CallKind.Reload, Inst(), new CallResult.Failed("preflight", V)))
            .Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void A_cancelled_call_fails() =>
        Decide(RegOk(), Start(new CallResult.Cancelled())).Verdict.Should().Be(ActivationVerdict.Failed);

    [Theory]
    [InlineData(RefusalKind.LeaseLost)]
    [InlineData(RefusalKind.BudgetSpent)]
    public void A_lease_or_budget_refusal_fails(RefusalKind kind) =>
        Decide(RegOk(), Start(new CallResult.Refused(kind))).Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void A_stopping_refusal_alone_is_interrupted() =>
        Decide(RegOk(), Start(new CallResult.Refused(RefusalKind.Stopping)))
            .Verdict.Should().Be(ActivationVerdict.Interrupted);

    [Fact]
    public void A_failure_beside_a_stopping_refusal_is_failed_whatever_the_order()
    {
        Decide(RegOk(), Start(new CallResult.Refused(RefusalKind.Stopping)), Start(new CallResult.Failed("x", V)))
            .Verdict.Should().Be(ActivationVerdict.Failed);
        Decide(RegOk(), Start(new CallResult.Failed("x", V)), Start(new CallResult.Refused(RefusalKind.Stopping)))
            .Verdict.Should().Be(ActivationVerdict.Failed);
    }

    [Fact]
    public void Stop_results_gone_not_applicable_and_skipped_count_for_nothing() =>
        Decide(RegOk(),
                new ActivationCall(CallKind.Stop, Inst(), new CallResult.FailedToStop("dispose threw", "1.9.0")),
                new ActivationCall(CallKind.Stop, Inst(), new CallResult.Stopped()),
                Start(new CallResult.Gone()),
                Start(new CallResult.NotApplicable()),
                Start(new CallResult.SkippedSafeMode()))
            .Verdict.Should().Be(ActivationVerdict.Succeeded);

    [Fact]
    public void A_host_failure_around_the_activation_fails() =>
        ActivationVerdictFunction.Decide(V, new[] { RegOk() }, hostFailure: "enabled-set read failed", stopping: false)
            .Should().Be((ActivationVerdict.Failed, "enabled-set read failed"));

    [Fact]
    public void After_stopping_a_failed_result_is_an_interruption_not_a_failure() =>
        DecideStopping(RegOk(), Start(new CallResult.Failed("disposed", V)))
            .Verdict.Should().Be(ActivationVerdict.Interrupted);

    [Fact]
    public void After_stopping_a_registration_that_did_not_complete_is_an_interruption_not_a_missing_registration() =>
        DecideStopping(RegResult(new CallResult.Cancelled()))
            .Verdict.Should().Be(ActivationVerdict.Interrupted);

    [Fact]
    public void After_stopping_a_host_failure_is_an_interruption() =>
        ActivationVerdictFunction.Decide(V, new[] { RegOk() }, hostFailure: "bracket lift threw", stopping: true)
            .Verdict.Should().Be(ActivationVerdict.Interrupted);

    [Fact]
    public void After_stopping_a_host_failure_before_any_registration_is_an_interruption() =>
        ActivationVerdictFunction.Decide(V, [], hostFailure: "stopping before boot finished", stopping: true)
            .Verdict.Should().Be(ActivationVerdict.Interrupted);

    [Fact]
    public void After_stopping_no_registration_and_no_host_failure_still_fails() =>
        DecideStopping().Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void After_stopping_an_ok_at_another_version_still_fails() =>
        DecideStopping(RegOk(), Start(new CallResult.Ok("1.9.0")))
            .Verdict.Should().Be(ActivationVerdict.Failed);

    [Fact]
    public void After_stopping_a_stop_result_still_counts_for_nothing() =>
        DecideStopping(RegOk(), new ActivationCall(CallKind.Stop, Inst(), new CallResult.FailedToStop("disposed", "1.9.0")))
            .Verdict.Should().Be(ActivationVerdict.Succeeded);

    [Fact]
    public void After_stopping_an_all_ok_activation_still_succeeds() =>
        DecideStopping(RegOk(), Start(new CallResult.Ok(V)))
            .Verdict.Should().Be(ActivationVerdict.Succeeded);

    [Fact]
    public void The_reason_of_a_failure_names_the_bad_call() =>
        Decide(RegOk(), Start(new CallResult.Failed("factory threw", V))).Reason.Should().Contain("factory threw");

    [Fact]
    public void A_success_has_no_reason() =>
        Decide(RegOk()).Reason.Should().BeNull();

    [Fact]
    public void An_outcome_that_ran_carries_its_verdict_and_its_calls()
    {
        var calls = new[] { RegOk(), Start(new CallResult.Failed("x", V)) };

        var outcome = ActivationOutcome.Ran(V, calls, hostFailure: null, stopping: false);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.DidNotRun.Should().BeNull();
        outcome.Calls.Should().Equal(calls);
    }

    [Fact]
    public void An_outcome_that_did_not_run_has_no_verdict_and_no_calls()
    {
        var outcome = ActivationOutcome.NotRun(V, DidNotRunReason.Busy, "another activation holds the seam");

        outcome.Verdict.Should().BeNull();
        outcome.DidNotRun.Should().Be(DidNotRunReason.Busy);
        outcome.Calls.Should().BeEmpty();
    }

    [Fact]
    public void An_outcome_that_ran_keeps_its_host_failure()
    {
        ActivationOutcome.Ran(V, [], "boom", stopping: false).HostFailure.Should().Be("boom");
        ActivationOutcome.NotRun(V, DidNotRunReason.Busy, "held").HostFailure.Should().BeNull();
    }
}
