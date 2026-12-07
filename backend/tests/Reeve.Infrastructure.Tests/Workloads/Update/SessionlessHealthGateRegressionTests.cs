using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Tests.Workloads.HealthGate;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Workloads.Core.HealthGate;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class SessionlessHealthGateRegressionTests
{
    private static readonly DateTimeOffset ApplyAt = new(2026, 8, 14, 22, 24, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private static readonly ProtocolRange SidecarRange = new("1", "1");
    private static readonly WorkloadProtocol Module = new() { Version = "1", MinSupported = "1" };
    private const string AppliedSpecHash = "sha256:applied-nplus1";
    private const string ToVersion = "0.3.1";

    private static HealthGateConfig Config(HealthGateCertification certification) => new()
    {
        ExpectedSpecHash = AppliedSpecHash,
        ApplyTimestampUtc = ApplyAt,
        ToVersion = ToVersion,
        CurrentExtensions = ReeveGateCertifier.Extension(Module),
        CandidateExtensions = ReeveGateCertifier.Extension(Module),
        Timeout = Timeout,
        Certification = certification,
    };

    private static HealthGateObservation IdleScanObservation()
        => new(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Pulling);

    [Fact]
    public void Session_certification_of_an_idle_scan_workload_never_passes_and_never_even_times_out()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= TimeSpan.FromHours(1); t += TimeSpan.FromMinutes(5))
        {
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(HealthGateCertification.HostEvidence), IdleScanObservation(), clock, ApplyAt.Add(t));
            clock = result.Clock;

            result.Verdict.Should().Be(HealthGateVerdict.Pending);
        }

        clock.ClockStartedAtUtc.Should().BeNull("a NotFound/Pulling provider never starts the timeout budget");
    }

    [Fact]
    public void Applied_certification_of_an_idle_scan_workload_passes_on_the_first_tick()
    {
        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(HealthGateCertification.AppliedSpec), IdleScanObservation(), HealthGateClockState.Initial, ApplyAt.AddSeconds(30));

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
        result.Reason.Should().BeNull();
    }

    [Fact]
    public void Applied_certification_passes_while_a_scan_run_is_in_flight_or_armed()
    {
        foreach (var readiness in new[] { WorkloadProviderReadiness.Running, WorkloadProviderReadiness.Ready })
        {
            var result = WorkloadHealthGateEvaluator.Evaluate(
                Config(HealthGateCertification.AppliedSpec),
                new HealthGateObservation(RolloutEvidence.NoCandidate, readiness),
                HealthGateClockState.Initial,
                ApplyAt.AddSeconds(30));

            result.Verdict.Should().Be(HealthGateVerdict.Passed, "readiness {0} is a resting scan state", readiness);
        }
    }

    [Fact]
    public void Applied_certification_still_fails_closed_on_a_fatal_crash()
    {
        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(HealthGateCertification.AppliedSpec),
            new HealthGateObservation(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.FatalCrash, RestartCount: 7),
            HealthGateClockState.Initial,
            ApplyAt.AddSeconds(30));

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        result.Reason.Should().Be(HealthGateFailureReason.CrashLoop);
    }

    [Fact]
    public void Applied_certification_pauses_rather_than_certifying_while_the_provider_is_unreachable()
    {
        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(HealthGateCertification.AppliedSpec),
            new HealthGateObservation(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Unknown),
            HealthGateClockState.Initial,
            ApplyAt.AddSeconds(30));

        result.Verdict.Should().Be(HealthGateVerdict.Pending);
        result.Clock.PausedSinceUtc.Should().NotBeNull();
    }

    [Fact]
    public void Provider_certification_passes_on_provider_ready_without_any_session()
    {
        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(HealthGateCertification.ProviderReady),
            new HealthGateObservation(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            ApplyAt.AddSeconds(30));

        result.Verdict.Should().Be(HealthGateVerdict.Passed);
    }

    [Fact]
    public void Provider_certification_stays_pending_until_ready_and_then_times_out()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= Timeout + TimeSpan.FromSeconds(30); t += TimeSpan.FromSeconds(30))
        {
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(HealthGateCertification.ProviderReady),
                new HealthGateObservation(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Running),
                clock,
                ApplyAt.Add(t));
            clock = result.Clock;
        }

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        result.Reason.Should().Be(HealthGateFailureReason.Timeout);
    }

    [Fact]
    public async Task Provider_certification_still_fails_fatally_on_a_wrong_image_that_does_connect()
    {
        var now = ApplyAt.AddSeconds(30);
        var wrongImage = new WorkloadSessionInfo(
            InstanceId: Guid.NewGuid(),
            SessionId: Guid.NewGuid(),
            SpecHash: "sha256:some-other-spec",
            Protocol: SidecarRange,
            AppVersion: ToVersion,
            ApiSchema: null,
            ConnectedAtUtc: ApplyAt.AddSeconds(5),
            LastActivityUtc: now,
            TokenExpiresAtUtc: null);

        var config = Config(HealthGateCertification.ProviderReady);
        var result = WorkloadHealthGateEvaluator.Evaluate(
            config,
            new HealthGateObservation(
                await ReeveGateCertifier.CertifyAsync(wrongImage, config, now),
                WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            now);

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        result.Reason.Should().Be(HealthGateFailureReason.HostEvidence);
        result.HostFailureCode.Should().Be(SessionIdentityFailures.SpecHashMismatch);
    }

    [Fact]
    public void Sessionless_certification_ignores_an_unreadable_presence_store_the_session_arm_pauses_on()
    {
        var faulted = new HealthGateObservation(RolloutEvidence.Unavailable, WorkloadProviderReadiness.Ready);
        var now = ApplyAt.AddSeconds(30);

        WorkloadHealthGateEvaluator.Evaluate(Config(HealthGateCertification.ProviderReady), faulted, HealthGateClockState.Initial, now)
            .Verdict.Should().Be(HealthGateVerdict.Passed);

        var sessionArm = WorkloadHealthGateEvaluator.Evaluate(
            Config(HealthGateCertification.HostEvidence), faulted, HealthGateClockState.Initial, now);
        sessionArm.Verdict.Should().Be(HealthGateVerdict.Pending);
        sessionArm.Clock.PausedSinceUtc.Should().NotBeNull();
    }

    [Fact]
    public void Session_certification_still_requires_a_session_even_when_the_provider_is_ready()
    {
        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(HealthGateCertification.HostEvidence),
            new HealthGateObservation(RolloutEvidence.NoCandidate, WorkloadProviderReadiness.Ready),
            HealthGateClockState.Initial,
            ApplyAt.AddSeconds(30));

        result.Verdict.Should().Be(HealthGateVerdict.Pending);
    }
}
