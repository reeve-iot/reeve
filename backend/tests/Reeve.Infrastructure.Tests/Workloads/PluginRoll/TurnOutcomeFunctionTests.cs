using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class TurnOutcomeFunctionTests
{
    private const string V = "2.6.0";
    private static readonly FaultSubject Registration = new FaultSubject.Registration("zwave");
    private int _endStateReads;

    private static ActivationCall RegistrationResult(CallResult result) => new(CallKind.Registration, Registration, result);

    private static ActivationCall Start(CallResult result) =>
        new(CallKind.Start, new FaultSubject.Instance(Guid.NewGuid()), result);

    private static ActivationOutcome Ran(params ActivationCall[] calls) =>
        ActivationOutcome.Ran(V, calls, hostFailure: null, stopping: false);

    private static TypeRuntimeState State(ReplicaTypeState state, string? version, SafeModeCause safeMode = SafeModeCause.Off) =>
        new("zwave", state, version, safeMode, []);

    private Func<TypeRuntimeState> Reads(TypeRuntimeState state) => () =>
    {
        _endStateReads++;
        return state;
    };

    private (TurnOutcome Outcome, string Reason) Decide(ActivationOutcome activation, TypeRuntimeState endState) =>
        TurnOutcomeFunction.Decide(activation, Reads(endState), V);

    public static TheoryData<ReplicaTypeState, string?> LaggardEndStates() => new()
    {
        { ReplicaTypeState.Starting, null },
        { ReplicaTypeState.Mixed, null },
        { ReplicaTypeState.NotRegistered, null },
        { ReplicaTypeState.LoadedAt, "2.5.0" },
    };

    public static TheoryData<ReplicaTypeState, SafeModeCause> SkippedEndStates() => new()
    {
        { ReplicaTypeState.LoadedAt, SafeModeCause.Off },
        { ReplicaTypeState.LoadedAtNeedsRestart, SafeModeCause.Off },
        { ReplicaTypeState.RegisteredAtNothingRunning, SafeModeCause.Off },
        { ReplicaTypeState.NotRegistered, SafeModeCause.Manual },
    };

    [Fact]
    public void Did_not_run_is_did_not_run_with_its_reason_and_reads_no_end_state()
    {
        var (outcome, reason) = Decide(
            ActivationOutcome.NotRun(V, DidNotRunReason.NotReady, "the plugin runtime is not ready"),
            State(ReplicaTypeState.Starting, null));

        outcome.Should().Be(TurnOutcome.DidNotRun);
        reason.Should().Contain("the plugin runtime is not ready");
        _endStateReads.Should().Be(0);
    }

    [Fact]
    public void A_failed_verdict_is_failed_with_its_reason()
    {
        var failedStart = Ran(RegistrationResult(new CallResult.Ok(V)), Start(new CallResult.Failed("socket refused", V)));
        var noRegistration = Ran(Start(new CallResult.Ok(V)));
        var loaded = State(ReplicaTypeState.LoadedAt, V);

        Decide(failedStart, loaded).Should().Match<(TurnOutcome Outcome, string Reason)>(
            r => r.Outcome == TurnOutcome.Failed && r.Reason.Contains("socket refused"));
        Decide(noRegistration, loaded).Should().Match<(TurnOutcome Outcome, string Reason)>(
            r => r.Outcome == TurnOutcome.Failed && r.Reason.Contains(noRegistration.Reason!));
        _endStateReads.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(LaggardEndStates))]
    public void A_succeeded_activation_whose_replica_then_reads_starting_mixed_not_registered_or_another_version_is_failed_naming_the_state(
        ReplicaTypeState state, string? version)
    {
        var (outcome, reason) = Decide(Ran(RegistrationResult(new CallResult.Ok(V))), State(state, version));

        outcome.Should().Be(TurnOutcome.Failed);
        reason.Should().Contain(RollStates.Describe(state, version, SafeModeCause.Off));
        _endStateReads.Should().Be(1);
    }

    [Fact]
    public void A_succeeded_turn_names_the_blocks_outcome_this_replica_recorded_at_the_target()
    {
        var fallback = new BlockSwapOutcome(V, PartSwapResult.AfterRestart, "block `zwave.set` changed shape");
        var stale = new BlockSwapOutcome("2.5.0", PartSwapResult.AfterRestart, "block `zwave.old` changed shape");
        var ran = Ran(RegistrationResult(new CallResult.Ok(V)));

        Decide(ran, State(ReplicaTypeState.LoadedAt, V) with { Blocks = fallback }).Reason.Should().Contain(fallback.Describe());
        Decide(ran, State(ReplicaTypeState.LoadedAt, V) with { Blocks = stale }).Reason.Should().NotContain(stale.Describe());
    }

    [Fact]
    public void A_succeeded_turn_names_the_alert_subscriber_outcome_this_replica_recorded_at_the_target()
    {
        var fallback = AlertSubscriberSwapOutcome.AfterRestart(V, "`Acme.Notify` could not be built: boom");
        var stale = AlertSubscriberSwapOutcome.AfterRestart("2.5.0", "`Acme.Old` could not be built: gone");
        var ran = Ran(RegistrationResult(new CallResult.Ok(V)));

        Decide(ran, State(ReplicaTypeState.LoadedAt, V) with { AlertSubscribers = fallback }).Reason.Should().Contain(fallback.Describe());
        Decide(ran, State(ReplicaTypeState.LoadedAt, V) with { AlertSubscribers = stale }).Reason.Should().NotContain(stale.Describe());
    }

    [Fact]
    public void A_succeeded_activation_whose_end_state_cannot_be_read_is_failed()
    {
        var (outcome, reason) = TurnOutcomeFunction.Decide(
            Ran(RegistrationResult(new CallResult.Ok(V))), () => throw new InvalidOperationException("registry disposed"), V);

        outcome.Should().Be(TurnOutcome.Failed);
        reason.Should().Contain("registry disposed");
    }

    [Theory]
    [MemberData(nameof(SkippedEndStates))]
    public void A_succeeded_activation_whose_replica_reads_a_skipped_state_succeeds(ReplicaTypeState state, SafeModeCause safeMode)
    {
        var (outcome, _) = Decide(Ran(RegistrationResult(new CallResult.Ok(V))), State(state, V, safeMode));

        outcome.Should().Be(TurnOutcome.Succeeded);
        _endStateReads.Should().Be(1);
    }

    [Fact]
    public void An_interrupted_verdict_is_interrupted_and_reads_no_end_state()
    {
        var interrupted = ActivationOutcome.Ran(
            V, [RegistrationResult(new CallResult.Failed("host stopping", V))], hostFailure: null, stopping: true);

        var (outcome, reason) = Decide(interrupted, State(ReplicaTypeState.Starting, null));

        outcome.Should().Be(TurnOutcome.Interrupted);
        reason.Should().Contain(interrupted.Reason!);
        _endStateReads.Should().Be(0);
    }

    [Fact]
    public void A_reported_failure_is_failed_even_when_stopping_followed()
    {
        var activation = Ran(
            RegistrationResult(new CallResult.Ok(V)),
            Start(new CallResult.Failed("socket refused", V)),
            Start(new CallResult.Refused(RefusalKind.Stopping)));

        var (outcome, reason) = Decide(activation, State(ReplicaTypeState.LoadedAt, V));

        outcome.Should().Be(TurnOutcome.Failed);
        reason.Should().Contain("socket refused");
    }
}
