using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Tests.Workloads.HealthGate;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core.HealthGate;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class HealthGateSwapAnchorTests
{
    private static readonly DateTimeOffset ApplyStart = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan BlockingApplyDuration = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan FastConnectDelay = TimeSpan.FromSeconds(3);
    private static readonly DateTimeOffset FastSidecarConnectedAt = ApplyStart + FastConnectDelay;

    private static readonly DateTimeOffset OldCompletionAnchor = ApplyStart + BlockingApplyDuration;

    private static readonly DateTimeOffset FirstGateTick = ApplyStart + TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private static readonly ProtocolRange SidecarRange = new("1", "1");
    private static readonly WorkloadProtocol Module = new() { Version = "1", MinSupported = "1" };
    private const string AppliedSpecHash = "sha256:applied-nplus1";
    private const string ToVersion = "2.6.0";

    private static HealthGateConfig Config(DateTimeOffset applyTimestamp) => new()
    {
        ExpectedSpecHash = AppliedSpecHash,
        ApplyTimestampUtc = applyTimestamp,
        ToVersion = ToVersion,
        CurrentExtensions = ReeveGateCertifier.Extension(Module),
        CandidateExtensions = ReeveGateCertifier.Extension(Module),
        Timeout = Timeout,
        Certification = HealthGateCertification.HostEvidence,
    };

    private static WorkloadSessionInfo NewSidecarSession(DateTimeOffset connectedAt, DateTimeOffset lastHeartbeat) => new(
        InstanceId: Guid.NewGuid(),
        SessionId: Guid.NewGuid(),
        SpecHash: AppliedSpecHash,
        Protocol: SidecarRange,
        AppVersion: ToVersion,
        ApiSchema: null,
        ConnectedAtUtc: connectedAt,
        LastActivityUtc: lastHeartbeat,
        TokenExpiresAtUtc: null);

    private static async Task<HealthGateObservation> ReadyWith(
        WorkloadSessionInfo session, HealthGateConfig config, DateTimeOffset now)
        => new(await ReeveGateCertifier.CertifyAsync(session, config, now), WorkloadProviderReadiness.Ready);

    [Fact]
    public async Task Fast_sidecar_connecting_during_the_blocking_apply_certifies_with_apply_start_anchor()
    {
        var session = NewSidecarSession(connectedAt: FastSidecarConnectedAt, lastHeartbeat: FirstGateTick);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: ApplyStart),
            await ReadyWith(session, Config(applyTimestamp: ApplyStart), FirstGateTick),
            HealthGateClockState.Initial,
            FirstGateTick);

        result.Verdict.Should().Be(HealthGateVerdict.Passed,
            "with the anchor at apply-START, a sidecar that connected during the blocking provider apply is post-apply "
            + "and — with a matching specHash echo, appVersion, protocol, fresh heartbeat and Ready provider — certifies");
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Stale_outgoing_sidecar_connected_before_apply_start_is_not_accepted_as_post_apply()
    {
        var outgoing = NewSidecarSession(
            connectedAt: ApplyStart - FastConnectDelay, lastHeartbeat: FirstGateTick);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: ApplyStart),
            await ReadyWith(outgoing, Config(applyTimestamp: ApplyStart), FirstGateTick),
            HealthGateClockState.Initial,
            FirstGateTick);

        result.Verdict.Should().Be(HealthGateVerdict.Pending,
            "a session established before apply-START is the outgoing sidecar — it is not post-apply evidence and "
            + "must not certify (it stays pre-apply, not a pass, not a fatal fail)");
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Old_completion_anchor_rejects_the_same_fast_sidecar_as_pre_apply()
    {
        var session = NewSidecarSession(connectedAt: FastSidecarConnectedAt, lastHeartbeat: FirstGateTick);

        var result = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: OldCompletionAnchor),
            await ReadyWith(session, Config(applyTimestamp: OldCompletionAnchor), FirstGateTick),
            HealthGateClockState.Initial,
            FirstGateTick);

        result.Verdict.Should().Be(HealthGateVerdict.Pending,
            "with the anchor at apply-COMPLETION, the fast session's ConnectedAtUtc is BEFORE the "
            + "anchor, so the correct new session is wrongly rejected as pre-apply");
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Single_differentiator_is_anchor_at_start_vs_completion_for_the_identical_observation()
    {
        var session = NewSidecarSession(connectedAt: FastSidecarConnectedAt, lastHeartbeat: FirstGateTick);
        var observation = await ReadyWith(session, Config(applyTimestamp: ApplyStart), FirstGateTick);

        var withStartAnchor = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: ApplyStart), observation, HealthGateClockState.Initial, FirstGateTick);
        var withCompletionAnchor = WorkloadHealthGateEvaluator.Evaluate(
            Config(applyTimestamp: OldCompletionAnchor), observation, HealthGateClockState.Initial, FirstGateTick);

        withStartAnchor.Verdict.Should().Be(HealthGateVerdict.Passed);
        withCompletionAnchor.Verdict.Should().Be(HealthGateVerdict.Pending);
        withStartAnchor.Verdict.Should().NotBe(withCompletionAnchor.Verdict,
            "anchor-at-START vs anchor-at-COMPLETION is the sole differentiator between certify and pre-apply-reject");
    }

    [Fact]
    public async Task Old_completion_anchor_never_certifies_fast_sidecar_and_times_out()
    {
        var clock = HealthGateClockState.Initial;
        HealthGateTickResult result = default!;

        for (var t = TimeSpan.Zero; t <= Timeout + TimeSpan.FromSeconds(30); t += TimeSpan.FromSeconds(30))
        {
            var now = FirstGateTick + t;
            var session = NewSidecarSession(connectedAt: FastSidecarConnectedAt, lastHeartbeat: now);
            result = WorkloadHealthGateEvaluator.Evaluate(
                Config(applyTimestamp: OldCompletionAnchor),
                await ReadyWith(session, Config(applyTimestamp: OldCompletionAnchor), now),
                clock,
                now);
            result.Verdict.Should().NotBe(HealthGateVerdict.Passed,
                "the completion anchor never accepts the fast-during-apply session");
            clock = result.Clock;
        }

        result.Verdict.Should().Be(HealthGateVerdict.Failed);
        result.Reason.Should().Be(HealthGateFailureReason.Timeout,
            "anchoring at completion times the gate out after 5 minutes and rolls back");
    }
}
