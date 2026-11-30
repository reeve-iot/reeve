using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.HealthGate;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Manifest;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HealthGate;

public sealed class ReeveSeamsAgainstTheGateTests
{
    private const string FromVersion = ReeveGateComposition.FromVersion;
    private const string ToVersion = ReeveGateComposition.ToVersion;
    private static readonly Guid ControllerId = Guid.Parse("0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44");
    private static readonly Guid BridgeId = Guid.Parse("7c3d2e19-81b5-4f0a-a6d4-2b9e8c1f5a37");
    private static readonly Guid ScanId = Guid.Parse("2d6f8a1c-5b3e-4f7d-9a0c-1e2b3c4d5e6f");
    private static readonly DateTimeOffset Now = new(2031, 1, 1, 0, 10, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AppliedAt = Now.AddSeconds(-130);

    [Fact]
    public async Task A_session_that_certifies_carries_the_whole_tick_to_Passed()
    {
        using var gate = Compose();
        var controller = await ItemAsync(gate, "controller");
        await gate.Presence.UpsertAsync(Session(ControllerId, controller.TargetSpec.SpecHash));

        var tick = await gate.TickAsync(ReeveGateComposition.Forward(controller, AppliedAt));

        tick.Verdict.Should().Be(WorkloadHealthGateVerdict.Passed, tick.Detail);
    }

    [Fact]
    public async Task A_session_that_connected_before_the_apply_is_the_outgoing_one_and_does_not_certify()
    {
        using var gate = Compose();
        var controller = await ItemAsync(gate, "controller");
        await gate.Presence.UpsertAsync(Session(ControllerId, controller.TargetSpec.SpecHash) with
        {
            ConnectedAtUtc = AppliedAt.AddSeconds(-1),
        });

        var tick = await gate.TickAsync(ReeveGateComposition.Forward(controller, AppliedAt));

        tick.Verdict.Should().Be(WorkloadHealthGateVerdict.Pending);
    }

    [Fact]
    public async Task The_outgoing_pod_reconnecting_after_the_anchor_is_waited_out_until_the_new_pod_answers()
    {
        using var gate = Compose();
        var controller = await ItemAsync(gate, "controller");
        var request = ReeveGateComposition.Forward(controller, AppliedAt);
        await gate.Presence.UpsertAsync(Session(ControllerId, controller.PreviousSpec!.SpecHash) with
        {
            ConnectedAtUtc = AppliedAt.AddSeconds(4),
        });
        gate.Status.Current = new WorkloadStatus { Phase = WorkloadProviderPhase.Running, ProviderReady = false };

        var whileRunning = await gate.TickAsync(request);
        gate.Status.Current = new WorkloadStatus { Phase = WorkloadProviderPhase.Ready, ProviderReady = true };
        var whileReady = await gate.TickAsync(request);
        await gate.Presence.UpsertAsync(Session(ControllerId, controller.TargetSpec.SpecHash) with
        {
            ConnectedAtUtc = AppliedAt.AddSeconds(12),
        });
        var afterNewPod = await gate.TickAsync(request);

        whileRunning.Verdict.Should().Be(WorkloadHealthGateVerdict.Pending, whileRunning.Detail);
        whileReady.Verdict.Should().Be(
            WorkloadHealthGateVerdict.Pending, "the provider's readiness is the old pod's, not the new one's");
        afterNewPod.Verdict.Should().Be(WorkloadHealthGateVerdict.Passed, afterNewPod.Detail);
    }

    [Fact]
    public async Task A_hash_that_is_neither_the_applied_nor_the_outgoing_one_still_fails_the_gate()
    {
        using var gate = Compose();
        var controller = await ItemAsync(gate, "controller");
        var request = ReeveGateComposition.Forward(controller, AppliedAt);
        await gate.Presence.UpsertAsync(Session(ControllerId, controller.PreviousSpec!.SpecHash) with
        {
            ConnectedAtUtc = AppliedAt.AddSeconds(4),
        });
        var outgoing = await gate.TickAsync(request);
        await gate.Presence.UpsertAsync(Session(ControllerId, "sha256:other") with
        {
            ConnectedAtUtc = AppliedAt.AddSeconds(12),
        });

        var unknown = await gate.TickAsync(request);

        outgoing.Verdict.Should().Be(WorkloadHealthGateVerdict.Pending);
        unknown.Verdict.Should().Be(WorkloadHealthGateVerdict.Failed);
        unknown.FailureReason.Should().Be(SessionIdentityFailures.SpecHashMismatch);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Without_an_outgoing_spec_a_post_apply_session_on_another_hash_fails_the_gate(string? outgoingHash)
    {
        using var gate = Compose();
        var controller = await ItemAsync(gate, "controller");
        await gate.Presence.UpsertAsync(Session(ControllerId, controller.PreviousSpec!.SpecHash) with
        {
            ConnectedAtUtc = AppliedAt.AddSeconds(4),
        });

        var tick = await gate.TickAsync(
            ReeveGateComposition.Forward(controller, AppliedAt) with { OutgoingSpecHash = outgoingHash });

        tick.Verdict.Should().Be(WorkloadHealthGateVerdict.Failed);
        tick.FailureReason.Should().Be(SessionIdentityFailures.SpecHashMismatch);
    }

    [Theory]
    [InlineData(60, WorkloadHealthGateVerdict.Passed)]
    [InlineData(30, WorkloadHealthGateVerdict.Pending)]
    public async Task The_cadence_is_the_sessions_own(int sessionHeartbeat, WorkloadHealthGateVerdict verdict)
    {
        using var gate = Compose();
        var controller = await ItemAsync(gate, "controller");
        await gate.Presence.UpsertAsync(Session(
            ControllerId, controller.TargetSpec.SpecHash, heartbeatSeconds: sessionHeartbeat, lastHeard: Now.AddSeconds(-100)));

        var tick = await gate.TickAsync(ReeveGateComposition.Forward(controller, AppliedAt));

        tick.Verdict.Should().Be(verdict);
    }

    [Fact]
    public async Task An_unreadable_session_pauses_the_clock_where_a_genuine_absence_starts_it()
    {
        using var faultedGate = Compose();
        var faultedItem = await ItemAsync(faultedGate, "controller");
        faultedGate.Presence.FaultReads = true;
        using var absentGate = Compose();
        var absentItem = await ItemAsync(absentGate, "controller");

        var faulted = await faultedGate.TickAsync(ReeveGateComposition.Forward(faultedItem, AppliedAt));
        var absent = await absentGate.TickAsync(ReeveGateComposition.Forward(absentItem, AppliedAt));

        faulted.Verdict.Should().Be(WorkloadHealthGateVerdict.Pending);
        faulted.NextClockState.PausedSinceUtc.Should().Be(Now);
        faulted.NextClockState.ClockStartedAtUtc.Should().BeNull();
        absent.Verdict.Should().Be(WorkloadHealthGateVerdict.Pending);
        absent.NextClockState.PausedSinceUtc.Should().BeNull();
        absent.NextClockState.ClockStartedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task Cancellation_reaches_the_caller_instead_of_reading_as_a_store_fault()
    {
        var store = Substitute.For<IWorkloadPresenceStore>();
        store.TryGetAsync(Arg.Any<Guid>(), Arg.Is<CancellationToken>(t => t.IsCancellationRequested))
            .Throws(new OperationCanceledException());
        var services = ReeveGateComposition.Compose(
            Manifests(), Rows(), Now, store, new ReeveGateComposition.CannedStatus(), ports => ports.UseReeveSessionSeams());
        using var gate = ReeveGateComposition.From(services, new WorkloadPresenceStoreFake(), new ReeveGateComposition.CannedStatus());
        var controller = await ItemAsync(gate, "controller");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => gate.TickAsync(ReeveGateComposition.Forward(controller, AppliedAt), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Under_adapter_session_the_candidate_is_required()
    {
        using var gate = Compose();
        var controller = await ItemAsync(gate, "controller");
        var bridge = await ItemAsync(gate, "bridge");
        var overdue = new WorkloadGateClockState { ClockStartedAtUtc = Now - ReeveGateComposition.GateTimeout - TimeSpan.FromMinutes(1) };

        var first = await gate.TickAsync(ReeveGateComposition.Forward(controller, AppliedAt));
        var last = await gate.TickAsync(ReeveGateComposition.Forward(controller, AppliedAt) with { PriorClockState = overdue });
        var container = await gate.TickAsync(ReeveGateComposition.Forward(bridge, AppliedAt));

        controller.Certification.Should().Be(WorkloadHealthGateCertification.HostEvidence);
        first.Verdict.Should().Be(WorkloadHealthGateVerdict.Pending, "a Ready provider alone does not certify it");
        last.Verdict.Should().Be(WorkloadHealthGateVerdict.Failed);
        last.FailureReason.Should().Be("Timeout");
        bridge.Certification.Should().Be(WorkloadHealthGateCertification.ProviderReady);
        container.Verdict.Should().Be(WorkloadHealthGateVerdict.Passed);
    }

    [Fact]
    public async Task Under_provider_ready_a_post_apply_candidate_that_fails_identity_still_fails_the_gate()
    {
        using var gate = Compose();
        var bridge = await ItemAsync(gate, "bridge");
        await gate.Presence.UpsertAsync(Session(BridgeId, "sha256:other"));

        var tick = await gate.TickAsync(ReeveGateComposition.Forward(bridge, AppliedAt));

        bridge.Certification.Should().Be(WorkloadHealthGateCertification.ProviderReady);
        tick.Verdict.Should().Be(WorkloadHealthGateVerdict.Failed);
        tick.FailureReason.Should().Be(SessionIdentityFailures.SpecHashMismatch);
        tick.Detail.Should().Be($"HELLO specHash 'sha256:other' != applied '{bridge.TargetSpec.SpecHash}'");
    }

    [Fact]
    public async Task Scan_per_node_certifies_on_the_applied_spec()
    {
        using var gate = Compose();
        gate.Status.Current = new WorkloadStatus { Phase = WorkloadProviderPhase.Pending, ProviderReady = false };
        var scan = await ItemAsync(gate, "scan");
        var controller = await ItemAsync(gate, "controller");

        var scanTick = await gate.TickAsync(ReeveGateComposition.Forward(scan, AppliedAt));
        var controllerTick = await gate.TickAsync(ReeveGateComposition.Forward(controller, AppliedAt));

        scan.Certification.Should().Be(WorkloadHealthGateCertification.AppliedSpec);
        scanTick.Verdict.Should().Be(WorkloadHealthGateVerdict.Passed, "nothing runs between scans, so nothing answers");
        controllerTick.Verdict.Should().Be(WorkloadHealthGateVerdict.Pending);
    }

    [Theory]
    [InlineData("live", WorkloadProviderPhase.Ready, true)]
    [InlineData("not live", WorkloadProviderPhase.Pending, false)]
    [InlineData("faulted", WorkloadProviderPhase.Pending, false)]
    public async Task Manuals_status_is_the_reference_status(string liveness, WorkloadProviderPhase phase, bool providerReady)
    {
        using var gate = Compose("""{"provider":"manual"}""");
        var controller = await ItemAsync(gate, "controller");
        if (liveness == "live")
        {
            await gate.Presence.UpsertAsync(Session(ControllerId, controller.TargetSpec.SpecHash));
        }

        gate.Presence.FaultReads = liveness == "faulted";
        var manual = gate.Services.GetRequiredService<IWorkloadProviderRegistry>().Resolve(ManualProvider.Id);

        var status = await manual.GetStatusAsync(controller.Reference);

        status.Phase.Should().Be(phase);
        status.ProviderReady.Should().Be(providerReady);
    }

    [Theory]
    [InlineData("controller")]
    [InlineData("bridge")]
    [InlineData("scan")]
    public async Task The_observed_version_is_read_whatever_the_mode(string workloadId)
    {
        using var gate = Compose();
        var item = await ItemAsync(gate, workloadId);
        await gate.Presence.UpsertAsync(Session(item.Reference.InstanceId, item.TargetSpec.SpecHash, appVersion: "1.1.7"));

        var observed = await gate.Services.GetRequiredService<IObservedWorkloadVersionReader>()
            .GetObservedAppVersionAsync(item.Reference.InstanceId);

        observed.Should().Be("1.1.7");
    }

    [Theory]
    [InlineData("adapter-session", "sha256:other", WorkloadPresenceSignalKind.PresentMismatched)]
    [InlineData("adapter-session", null, WorkloadPresenceSignalKind.Absent)]
    [InlineData("container", "sha256:other", WorkloadPresenceSignalKind.Absent)]
    public async Task The_engines_health_dispatch_asks_Reeves_contributor_for_adapter_session_only(
        string mode, string? sessionHash, WorkloadPresenceSignalKind expected)
    {
        using var gate = Compose();
        if (sessionHash is not null)
        {
            await gate.Presence.UpsertAsync(Session(ControllerId, sessionHash));
        }

        var dispatchType = typeof(IWorkloadHealthContributor).Assembly
            .GetType("Reeve.Workloads.Core.Health.WorkloadHealthContributorDispatch", throwOnError: true)!;
        var dispatch = gate.Services.GetRequiredService(dispatchType);
        var observe = (Task<WorkloadHealthContribution>)dispatchType.GetMethod("ObserveAsync")!.Invoke(
            dispatch,
            [
                new WorkloadHealthObservation
                {
                    InstanceId = ControllerId, HealthMode = new WorkloadHealthMode(mode), DesiredSpecHash = "sha256:desired",
                },
                CancellationToken.None,
            ])!;

        (await observe).Presence.Kind.Should().Be(expected);
    }

    [Fact]
    public async Task Start_up_refuses_a_second_certifier()
    {
        var services = ReeveGateComposition.Compose(
            Manifests(), Rows(), Now, new WorkloadPresenceStoreFake(), new ReeveGateComposition.CannedStatus(),
            ports => ports.UseReeveSessionSeams().Use<IRolloutCertifier, SecondCertifier>(ServiceLifetime.Singleton));
        await using var provider = services.BuildServiceProvider();

        var start = () => provider.RunReeveWorkloadsAsync(runMigrations: false);

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain($"2 implementations of {nameof(IRolloutCertifier)}");
    }

    [Fact]
    public void A_Manual_host_without_liveness_fails_ValidateHostPorts()
    {
        IReadOnlyList<MissingHostPort> withoutLiveness = [];
        InvalidOperationException? refusal = null;
        ReeveGateComposition.Compose(
            Manifests(), Rows(), Now, new WorkloadPresenceStoreFake(), new ReeveGateComposition.CannedStatus(),
            ports => ports
                .Use<IWorkloadHealthContributor, PresenceHealthContributor>(ServiceLifetime.Singleton)
                .Use<IRolloutCertifier, PresenceRolloutCertifier>(ServiceLifetime.Singleton)
                .Use<IObservedWorkloadVersionReader, PresenceObservedVersionReader>(ServiceLifetime.Singleton),
            builder: workloads =>
            {
                withoutLiveness = workloads.FindMissingHostPorts();
                refusal = Record.Exception(() => workloads.ValidateHostPorts()) as InvalidOperationException;
            });
        IReadOnlyList<MissingHostPort> withReeves = [];
        ReeveGateComposition.Compose(
            Manifests(), Rows(), Now, new WorkloadPresenceStoreFake(), new ReeveGateComposition.CannedStatus(),
            ports => ports.UseReeveSessionSeams(),
            builder: workloads => withReeves = workloads.FindMissingHostPorts());

        withoutLiveness.Select(m => m.Port).Should().Contain(typeof(IWorkloadExternalLiveness));
        refusal.Should().NotBeNull();
        refusal!.Message.Should().Contain(typeof(IWorkloadExternalLiveness).FullName);
        withReeves.Select(m => m.Port).Should().NotContain(typeof(IWorkloadExternalLiveness));
    }

    private static ReeveGateComposition Compose(string settingsRow = """{"provider":"docker"}""")
        => ReeveGateComposition.Build(Manifests(), Rows(), Now, settingsRow);

    private static async Task<WorkloadUpdatePlanItem> ItemAsync(ReeveGateComposition gate, string workloadId)
        => (await gate.PlanAsync()).Workloads.Single(w => w.WorkloadId == workloadId);

    private static (Guid, string)[] Rows() => [(ControllerId, "controller"), (BridgeId, "bridge"), (ScanId, "scan")];

    private static Dictionary<string, GroupManifestRead> Manifests() => new(StringComparer.Ordinal)
    {
        [FromVersion] = Read('a'),
        [ToVersion] = Read('b'),
    };

    private static GroupManifestRead Read(char digest)
    {
        var json = $$"""
            {"schemaVersion":1,"workloads":[
              {"id":"controller","displayName":"Controller",
               "image":{"ref":"ghcr.io/acme/controller","digest":"sha256:{{new string(digest, 64)}}"},
               "kind":"service","health":{"mode":"adapter-session","heartbeatSeconds":30},
               "extensions":{"reeve":{"protocol":{"version":"2","minSupported":"1"},"apiSchema":"3"} } },
              {"id":"bridge","displayName":"Bridge",
               "image":{"ref":"ghcr.io/acme/bridge","digest":"sha256:{{new string(digest, 64)}}"},
               "kind":"service","health":{"mode":"container"},
               "extensions":{"reeve":{"protocol":{"version":"2","minSupported":"1"} } } },
              {"id":"scan","displayName":"Scan",
               "image":{"ref":"ghcr.io/acme/scan","digest":"sha256:{{new string(digest, 64)}}"},
               "kind":"scan-per-node","health":{"mode":"container"},
               "extensions":{"reeve":{"protocol":{"version":"2","minSupported":"1"} } } }]}
            """;
        using var document = JsonDocument.Parse(json);
        var manifest = DeploymentManifestParser.Parse(document.RootElement, [], out var errors);
        errors.Should().BeEmpty();
        return new GroupManifestRead(manifest, Refused: false);
    }

    private static WorkloadPresenceEntry Session(
        Guid instanceId,
        string specHash,
        string appVersion = ToVersion,
        int heartbeatSeconds = 30,
        DateTimeOffset? lastHeard = null)
        => new(
            instanceId,
            "replica-a",
            Guid.Parse("3e1f9b2c-0d4a-4b6e-8c7f-1a2b3c4d5e6f"),
            specHash,
            appVersion,
            "3",
            "2",
            "2",
            AppliedAt.AddSeconds(5),
            lastHeard ?? Now,
            heartbeatSeconds);

    private sealed class SecondCertifier : IRolloutCertifier
    {
        public IReadOnlySet<WorkloadHealthMode> RequiredModes { get; } = new HashSet<WorkloadHealthMode>();

        public Task<RolloutEvidence> CertifyAsync(
            RolloutCertificationRequest request, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(RolloutEvidence.NoCandidate);
    }
}
