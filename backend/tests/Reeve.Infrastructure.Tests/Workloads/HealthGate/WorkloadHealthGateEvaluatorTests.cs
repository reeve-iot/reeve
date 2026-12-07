using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Core.HealthGate;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.HealthGate;

public sealed class WorkloadHealthGateEvaluatorTests
{
    private static readonly DateTimeOffset ApplyAt = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private static readonly WorkloadProtocol CurrentProtocol = Module("1", "1");
    private static readonly WorkloadProtocol CandidateProtocol = Module("1", "1");

    private static WorkloadProtocol Module(string version, string minSupported)
        => new() { Version = version, MinSupported = minSupported };

    private const string AppliedSpecHash = "sha256:applied-nplus1";
    private const string ToVersion = "2.6.0";

    private static HealthGateConfig Config(
        WorkloadProtocol? moduleN = null,
        WorkloadProtocol? moduleNPlus1 = null,
        string? toVersion = ToVersion,
        TimeSpan? timeout = null,
        string specHash = AppliedSpecHash,
        DateTimeOffset? applyTimestamp = null,
        string? expectedApiSchema = null) => new()
    {
        ExpectedSpecHash = specHash,
        ApplyTimestampUtc = applyTimestamp ?? ApplyAt,
        ToVersion = toVersion,
        CurrentExtensions = ReeveGateCertifier.Extension(moduleN ?? CurrentProtocol),
        CandidateExtensions = ReeveGateCertifier.Extension(moduleNPlus1 ?? CandidateProtocol, expectedApiSchema),
        Timeout = timeout ?? Timeout,
        Certification = HealthGateCertification.HostEvidence,
    };

    private static WorkloadSessionInfo GoodSession(
        DateTimeOffset connectedAt,
        DateTimeOffset lastHeartbeat,
        string? specHash = AppliedSpecHash,
        string appVersion = ToVersion,
        ProtocolRange? sidecar = null,
        string? apiSchema = null) => new(
        InstanceId: Guid.NewGuid(),
        SessionId: Guid.NewGuid(),
        SpecHash: specHash!,
        Protocol: sidecar ?? new ProtocolRange("1", "1"),
        AppVersion: appVersion,
        ApiSchema: apiSchema,
        ConnectedAtUtc: connectedAt,
        LastActivityUtc: lastHeartbeat,
        TokenExpiresAtUtc: null);

    private static HealthGateObservation Obs(
        RolloutEvidence evidence,
        WorkloadProviderReadiness readiness,
        int restartCount = 0) => new(evidence, readiness, restartCount);

    private static void ShouldFailOnHostEvidence(HealthGateTickResult result, string code, string because = "")
    {
        result.Reason.Should().Be(HealthGateFailureReason.HostEvidence, because);
        result.HostFailureCode.Should().Be(code, because);
        result.FailureReason.Should().Be(code, because);
    }

    [Fact]
    public async Task Ready_provider_with_post_apply_session_matching_everything_passes()
    {
        var now = ApplyAt.AddSeconds(30);
        var session = GoodSession(connectedAt: ApplyAt.AddSeconds(5), lastHeartbeat: now);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Passes_with_null_to_version_when_appversion_arbitrary()
    {
        var now = ApplyAt.AddSeconds(30);
        var session = GoodSession(ApplyAt.AddSeconds(5), now, appVersion: "anything-goes");

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(toVersion: null),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(toVersion: null), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
    }

    [Fact]
    public async Task Outgoing_sidecar_session_connected_before_apply_does_not_pass()
    {
        var now = ApplyAt.AddSeconds(30);
        var outgoing = GoodSession(connectedAt: ApplyAt.AddSeconds(-5), lastHeartbeat: now);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(outgoing, Config(), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Pending);
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Outgoing_sidecar_eventually_times_out_never_passes()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= Timeout + TimeSpan.FromSeconds(30); t += TimeSpan.FromSeconds(30))
        {
            var now = ApplyAt.Add(t);
            var outgoing = GoodSession(connectedAt: ApplyAt.AddSeconds(-5), lastHeartbeat: now);
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(await ReeveGateCertifier.CertifyAsync(outgoing, Config(), now), WorkloadProviderReadiness.Ready),
                clock,
                now);
            result.Verdict.Should().NotBe(HealthGateVerdict.Passed);
            clock = result.Clock;
        }

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        result.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public async Task SpecHash_mismatch_fails_immediately_even_before_timeout()
    {
        var now = ApplyAt.AddSeconds(30);
        var wrong = GoodSession(ApplyAt.AddSeconds(5), now, specHash: "sha256:the-old-N-hash");

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(wrong, Config(), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        ShouldFailOnHostEvidence(result, SessionIdentityFailures.SpecHashMismatch);
    }

    [Fact]
    public async Task Incompatible_with_module_n_only_fails_protocol()
    {
        var now = ApplyAt.AddSeconds(30);
        var moduleN = Module("1", "1");
        var moduleNPlus1 = Module("2", "2");
        var session = GoodSession(ApplyAt.AddSeconds(5), now, sidecar: new ProtocolRange("2", "2"));

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(moduleN: moduleN, moduleNPlus1: moduleNPlus1),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(moduleN: moduleN, moduleNPlus1: moduleNPlus1), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        ShouldFailOnHostEvidence(result, SessionIdentityFailures.ProtocolIncompatible);
    }

    [Fact]
    public async Task Incompatible_with_module_nplus1_only_fails_protocol()
    {
        var now = ApplyAt.AddSeconds(30);
        var moduleN = Module("1", "1");
        var moduleNPlus1 = Module("2", "2");
        var session = GoodSession(ApplyAt.AddSeconds(5), now, sidecar: new ProtocolRange("1", "1"));

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(moduleN: moduleN, moduleNPlus1: moduleNPlus1),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(moduleN: moduleN, moduleNPlus1: moduleNPlus1), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        ShouldFailOnHostEvidence(result, SessionIdentityFailures.ProtocolIncompatible);
    }

    [Fact]
    public async Task Compatible_with_both_modules_passes()
    {
        var now = ApplyAt.AddSeconds(30);
        var moduleN = Module("1", "1");
        var moduleNPlus1 = Module("2", "2");
        var session = GoodSession(ApplyAt.AddSeconds(5), now, sidecar: new ProtocolRange("2", "1"));

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(moduleN: moduleN, moduleNPlus1: moduleNPlus1),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(moduleN: moduleN, moduleNPlus1: moduleNPlus1), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
    }

    [Fact]
    public async Task A_sidecar_on_pair_contract_2_against_a_module_on_1_is_rejected_though_its_handshake_passes()
    {
        var now = ApplyAt.AddSeconds(30);
        var envelope = Module("1", "1");
        var session = GoodSession(ApplyAt.AddSeconds(5), now, sidecar: new ProtocolRange("1", "1"), apiSchema: "2");

        WorkloadProtocolPolicy.IsCompatibleWithBackend(session.Protocol).Should().BeTrue(
            "the sidecar speaks the backend's envelope — the handshake must pass");

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(moduleN: envelope, moduleNPlus1: envelope, expectedApiSchema: "1"),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(moduleN: envelope, moduleNPlus1: envelope, expectedApiSchema: "1"), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        ShouldFailOnHostEvidence(
            result,
            SessionIdentityFailures.ApiSchemaMismatch,
            "a mixed pair must fail on the PAIR axis — failing as ProtocolIncompatible would conflate the two axes");
    }

    [Fact]
    public async Task A_sidecar_reporting_no_pair_contract_against_a_declaring_module_is_rejected()
    {
        var now = ApplyAt.AddSeconds(30);
        var session = GoodSession(ApplyAt.AddSeconds(5), now, apiSchema: null);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(expectedApiSchema: "2"),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(expectedApiSchema: "2"), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        ShouldFailOnHostEvidence(result, SessionIdentityFailures.ApiSchemaMismatch);
    }

    [Fact]
    public async Task A_matching_pair_contract_passes()
    {
        var now = ApplyAt.AddSeconds(30);
        var session = GoodSession(ApplyAt.AddSeconds(5), now, apiSchema: "2");

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(expectedApiSchema: "2"),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(expectedApiSchema: "2"), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
    }

    [Fact]
    public async Task An_undeclared_pair_contract_leaves_the_gate_exactly_as_it_was()
    {
        var now = ApplyAt.AddSeconds(30);

        foreach (var reported in new[] { null, "7" })
        {
            var session = GoodSession(ApplyAt.AddSeconds(5), now, apiSchema: reported);

            var result = WorkloadHealthGateEvaluator.Evaluate(
                Config(expectedApiSchema: null),
                Obs(await ReeveGateCertifier.CertifyAsync(session, Config(expectedApiSchema: null), now), WorkloadProviderReadiness.Ready),
                HealthGateClockState.Initial,
                now);

            result.Verdict.Should().Be(
                HealthGateVerdict.Passed,
                "an undeclared pair contract must gate nothing (reported = {0})", reported ?? "<null>");
        }
    }

    [Fact]
    public async Task Unparseable_sidecar_protocol_fails_closed()
    {
        var now = ApplyAt.AddSeconds(30);
        var session = GoodSession(ApplyAt.AddSeconds(5), now, sidecar: new ProtocolRange("", ""));

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        ShouldFailOnHostEvidence(result, SessionIdentityFailures.ProtocolIncompatible);
    }

    [Fact]
    public async Task AppVersion_mismatch_when_to_version_present_fails()
    {
        var now = ApplyAt.AddSeconds(30);
        var session = GoodSession(ApplyAt.AddSeconds(5), now, appVersion: "2.5.0");

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(toVersion: "2.6.0"),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(toVersion: "2.6.0"), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        ShouldFailOnHostEvidence(result, SessionIdentityFailures.AppVersionMismatch);
    }

    [Fact]
    public async Task Stale_heartbeat_does_not_pass_stays_pending()
    {
        var now = ApplyAt.AddSeconds(200);
        var session = GoodSession(connectedAt: ApplyAt.AddSeconds(5), lastHeartbeat: ApplyAt.AddSeconds(0));

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Pending);
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Fresh_heartbeat_at_boundary_passes()
    {
        var now = ApplyAt.AddSeconds(120);
        var session = GoodSession(connectedAt: ApplyAt.AddSeconds(5), lastHeartbeat: now.AddSeconds(-90));

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
    }

    [Fact]
    public void Pulling_does_not_start_clock_and_never_times_out()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= TimeSpan.FromMinutes(20); t += TimeSpan.FromMinutes(1))
        {
            var now = ApplyAt.Add(t);
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Pulling),
                clock,
                now);
            result.Verdict.Should().Be(HealthGateVerdict.Pending);
            result.Clock.ClockStartedAtUtc.Should().BeNull("still-pulling must not start the timeout clock");
            clock = result.Clock;
        }
    }

    [Fact]
    public void Clock_starts_only_when_ready_observed_after_pulling()
    {
        var clock = HealthGateClockState.Initial;

        var atPulling = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Pulling),
            clock,
            ApplyAt.AddMinutes(10));
        atPulling.Clock.ClockStartedAtUtc.Should().BeNull();

        var atReady = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            atPulling.Clock,
            ApplyAt.AddMinutes(10));
        atReady.Clock.ClockStartedAtUtc.Should().Be(ApplyAt.AddMinutes(10));
        atReady.Verdict.Should().Be(HealthGateVerdict.Pending);
    }

    [Fact]
    public void FatalCrash_crashloop_fails_immediately()
    {
        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.FatalCrash, restartCount: 7),
            HealthGateClockState.Initial,
            ApplyAt.AddSeconds(10));

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        result.Reason.Should().Be(HealthGateFailureReason.CrashLoop);
    }

    [Fact]
    public void RetryableCrash_starts_clock_stays_pending_then_times_out()
    {
        var clock = HealthGateClockState.Initial;

        var first = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.RetryableCrash, restartCount: 1),
            clock,
            ApplyAt);
        first.Verdict.Should().Be(HealthGateVerdict.Pending);
        first.Clock.ClockStartedAtUtc.Should().Be(ApplyAt);
        clock = first.Clock;

        var mid = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.RetryableCrash, restartCount: 3),
            clock,
            ApplyAt.AddMinutes(4));
        mid.Verdict.Should().Be(HealthGateVerdict.Pending);
        clock = mid.Clock;

        var last = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.RetryableCrash, restartCount: 5),
            clock,
            ApplyAt.AddMinutes(5).AddSeconds(1));
        last.Verdict.Should().Be(HealthGateVerdict.Failed);
        last.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public void Unknown_provider_never_passes_and_never_times_out()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= TimeSpan.FromMinutes(30); t += TimeSpan.FromMinutes(2))
        {
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Unknown),
                clock,
                ApplyAt.Add(t));
            result.Verdict.Should().Be(HealthGateVerdict.Pending, "Unknown must fail closed — pause, never pass/timeout");
            clock = result.Clock;
        }
    }

    [Fact]
    public void Unreadable_presence_pauses_and_never_times_out()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= TimeSpan.FromMinutes(30); t += TimeSpan.FromMinutes(2))
        {
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(RolloutEvidence.Unavailable, WorkloadProviderReadiness.Ready),
                clock,
                ApplyAt.Add(t));
            result.Verdict.Should().Be(HealthGateVerdict.Pending);
            clock = result.Clock;
        }
    }

    [Fact]
    public async Task Long_outage_then_prompt_reconnect_still_passes_within_effective_budget()
    {
        var clock = HealthGateClockState.Initial;
        var start = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            clock,
            ApplyAt);
        start.Clock.ClockStartedAtUtc.Should().Be(ApplyAt);
        clock = start.Clock;

        for (var t = TimeSpan.FromMinutes(1); t <= TimeSpan.FromMinutes(10); t += TimeSpan.FromMinutes(1))
        {
            var paused = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(RolloutEvidence.Unavailable, WorkloadProviderReadiness.Ready),
                clock,
                ApplyAt.Add(t));
            paused.Verdict.Should().Be(HealthGateVerdict.Pending);
            clock = paused.Clock;
        }

        var now = ApplyAt.AddMinutes(10).AddSeconds(30);
        var session = GoodSession(connectedAt: ApplyAt.AddMinutes(10), lastHeartbeat: now);
        var recovered = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(), now), WorkloadProviderReadiness.Ready),
            clock,
            now);

        recovered.Verdict.Should().Be(HealthGateVerdict.Passed,
            "a 10-min outage must be excluded from the 5-min budget");
    }

    [Fact]
    public void Genuine_silence_with_healthy_gateway_times_out()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= TimeSpan.FromMinutes(6); t += TimeSpan.FromSeconds(30))
        {
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
                clock,
                ApplyAt.Add(t));
            clock = result.Clock;
        }

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        result.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public void After_pause_ends_one_reconnect_cycle_of_tolerance_before_counting_silence()
    {
        var clock = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            ApplyAt).Clock;

        var almostOut = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            clock,
            ApplyAt.AddMinutes(4).AddSeconds(30));
        almostOut.Verdict.Should().Be(HealthGateVerdict.Pending);
        clock = almostOut.Clock;

        for (var t = TimeSpan.FromSeconds(30); t <= TimeSpan.FromMinutes(3); t += TimeSpan.FromMinutes(1))
        {
            clock = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(RolloutEvidence.Unavailable, WorkloadProviderReadiness.Ready),
                clock,
                ApplyAt.AddMinutes(4).AddSeconds(30).Add(t)).Clock;
        }

        var recoveryNow = ApplyAt.AddMinutes(7).AddSeconds(30);
        var justRecovered = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            clock,
            recoveryNow);
        justRecovered.Verdict.Should().Be(HealthGateVerdict.Pending,
            "one reconnect cycle of tolerance is owed after gateway recovery before silence counts");

        var afterGrace = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            justRecovered.Clock,
            recoveryNow.AddMinutes(5));
        afterGrace.Verdict.Should().Be(HealthGateVerdict.Failed);
        afterGrace.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public void Flapping_gateway_does_not_re_arm_the_reconnect_grace_indefinitely_still_times_out()
    {
        var clock = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            ApplyAt).Clock;

        HealthGateTickResult result = default!;
        var unreadable = true;
        for (var t = TimeSpan.FromSeconds(30); t <= TimeSpan.FromMinutes(30); t += TimeSpan.FromSeconds(30))
        {
            var presence = unreadable
                ? RolloutEvidence.Unavailable
                : RolloutEvidence.NoCandidate;
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(),
                Obs(presence, WorkloadProviderReadiness.Ready),
                clock,
                ApplyAt.Add(t));
            result.Verdict.Should().NotBe(HealthGateVerdict.Passed);
            clock = result.Clock;
            unreadable = !unreadable;
        }

        result.Verdict.Should().Be(HealthGateVerdict.Failed,
            "a flapping gateway must not re-arm the reconnect grace on every recovery (bounded, not indefinite)");
        result.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public void No_session_ready_provider_times_out_at_boundary_not_before()
    {
        var clock = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            ApplyAt).Clock;

        var atBoundary = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            clock,
            ApplyAt.Add(Timeout));
        atBoundary.Verdict.Should().Be(HealthGateVerdict.Pending);

        var past = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            atBoundary.Clock,
            ApplyAt.Add(Timeout).AddSeconds(1));
        past.Verdict.Should().Be(HealthGateVerdict.Failed);
        past.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public void Per_plugin_timeout_override_is_honoured()
    {
        var shortTimeout = TimeSpan.FromMinutes(1);
        var clock = WorkloadHealthGateEvaluator.Evaluate(
            Config(timeout: shortTimeout),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            ApplyAt).Clock;

        var past = WorkloadHealthGateEvaluator.Evaluate(
            Config(timeout: shortTimeout),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            clock,
            ApplyAt.AddMinutes(1).AddSeconds(1));
        past.Verdict.Should().Be(HealthGateVerdict.Failed);
        past.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public async Task Session_arriving_after_clock_started_but_within_budget_passes()
    {
        var clock = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            ApplyAt).Clock;

        var now = ApplyAt.AddMinutes(2);
        var session = GoodSession(connectedAt: ApplyAt.AddMinutes(1), lastHeartbeat: now);
        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(), now), WorkloadProviderReadiness.Ready),
            clock,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
    }

    [Fact]
    public async Task Rollback_mode_accepts_a_live_pre_apply_session_on_identity()
    {
        var now = ApplyAt.AddSeconds(30);
        var undisturbed = GoodSession(connectedAt: ApplyAt.AddSeconds(-90), lastHeartbeat: now);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: DateTimeOffset.MinValue),
            Obs(await ReeveGateCertifier.CertifyAsync(undisturbed, Config(applyTimestamp: DateTimeOffset.MinValue), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Passed,
            "rollback mode (ApplyTimestampUtc == MinValue) accepts the undisturbed pre-apply session on identity");
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Forward_mode_still_rejects_the_same_pre_apply_session()
    {
        var now = ApplyAt.AddSeconds(30);
        var preApply = GoodSession(connectedAt: ApplyAt.AddSeconds(-90), lastHeartbeat: now);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: ApplyAt),
            Obs(await ReeveGateCertifier.CertifyAsync(preApply, Config(applyTimestamp: ApplyAt), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Pending,
            "forward mode keeps the connect-after-apply time gate — a pre-apply session never passes");
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Rollback_mode_still_fails_fatally_on_a_spec_hash_mismatch()
    {
        var now = ApplyAt.AddSeconds(30);
        var wrongImage = GoodSession(
            connectedAt: ApplyAt.AddSeconds(-90), lastHeartbeat: now, specHash: "sha256:the-old-N-hash");

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: DateTimeOffset.MinValue),
            Obs(await ReeveGateCertifier.CertifyAsync(wrongImage, Config(applyTimestamp: DateTimeOffset.MinValue), now), WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed,
            "rollback mode drops only the TIME gate — the identity (SpecHash) check still fires");
        ShouldFailOnHostEvidence(result, SessionIdentityFailures.SpecHashMismatch);
    }

    [Fact]
    public async Task Qualifying_session_but_provider_not_ready_does_not_pass()
    {
        var now = ApplyAt.AddSeconds(30);
        var session = GoodSession(connectedAt: ApplyAt.AddSeconds(5), lastHeartbeat: now);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(),
            Obs(await ReeveGateCertifier.CertifyAsync(session, Config(), now), WorkloadProviderReadiness.Running),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Pending);
        result.Reason.Should().BeNull();
    }
}
