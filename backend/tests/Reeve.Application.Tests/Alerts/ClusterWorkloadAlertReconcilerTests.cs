using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.Application.Tests.Alerts;

public sealed class ClusterWorkloadAlertReconcilerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly IReplicaBootStateStore bootStates = Substitute.For<IReplicaBootStateStore>();
    private readonly IRetainedVolumeService retainedVolumes = Substitute.For<IRetainedVolumeService>();
    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();
    private readonly IOpenAlertReader openAlerts = Substitute.For<IOpenAlertReader>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public ClusterWorkloadAlertReconcilerTests()
    {
        clock.UtcNow.Returns(Now);
        bootStates.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ReplicaBootStateRow>());
        retainedVolumes.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<RetainedVolume>());
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<OpenAlertRef>());
    }

    [Fact]
    public async Task A_replica_with_boot_failures_raises_an_error_alert_with_its_failure_details()
    {
        bootStates.ReadAllAsync(Arg.Any<CancellationToken>()).Returns([
            new ReplicaBootStateRow("reeve-2", 3, null, Now, "database unavailable")]);

        await Reconcile().ReconcileAsync();

        var request = await Raised("cluster.boot_failing");
        request.Fingerprint.Parameters.Should().Contain(new KeyValuePair<string, string>("replica", "reeve-2"));
        request.Severity.Should().Be(IssueSeverity.Error);
        request.Payload.Message.Should().Contain("3 times").And.Contain("database unavailable");
    }

    [Fact]
    public async Task A_replica_whose_latest_record_is_a_refusal_raises_no_boot_failure_alert()
    {
        bootStates.ReadAllAsync(Arg.Any<CancellationToken>()).Returns([
            new ReplicaBootStateRow("reeve-2", 3, null, Now, BootRefusal.ReasonPrefix + "another build holds a lease")]);

        await Reconcile().ReconcileAsync();

        await alerts.DidNotReceive().RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_open_boot_failure_alert_clears_when_a_refusal_becomes_the_latest_record()
    {
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["cluster.boot_failing"], new Dictionary<string, string?> { ["replica"] = "reeve-2" });
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, null)]);
        bootStates.ReadAllAsync(Arg.Any<CancellationToken>()).Returns([
            new ReplicaBootStateRow("reeve-2", 3, null, Now, BootRefusal.ReasonPrefix + "another build holds a lease")]);

        await Reconcile().ReconcileAsync();

        await alerts.Received(1).ClearAsync(fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>());
        await alerts.DidNotReceive().RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_boot_failure_after_a_refusal_raises_the_boot_failure_alert_again_without_the_refusal_prefix()
    {
        bootStates.ReadAllAsync(Arg.Any<CancellationToken>()).Returns([
            new ReplicaBootStateRow("reeve-2", 4, null, Now, "InvalidOperationException: database unavailable")]);

        await Reconcile().ReconcileAsync();

        var request = await Raised("cluster.boot_failing");
        request.Payload.Message.Should().Contain("4 times").And.Contain("database unavailable").And.NotContain(BootRefusal.ReasonPrefix);
    }

    [Fact]
    public async Task A_boot_alert_clears_when_the_failure_streak_returns_to_zero()
    {
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["cluster.boot_failing"], new Dictionary<string, string?> { ["replica"] = "reeve-2" });
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, null)]);

        await Reconcile().ReconcileAsync();

        await alerts.Received(1).ClearAsync(fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_active_retained_volume_raises_a_warning_alert_keyed_by_its_id()
    {
        var volume = RetainedVolume.Record(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), "zwave", "bridge", "state",
            "retained-state", "1Gi", VolumeCriticality.Critical, "network state", WorkloadProviderId.Parse("kubernetes"),
            RetainedVolumeSchemeId.Parse("kubernetes"), Guid.NewGuid(), Guid.NewGuid(), Now);
        retainedVolumes.ListActiveAsync(Arg.Any<CancellationToken>()).Returns([volume]);

        await Reconcile().ReconcileAsync();

        var request = await Raised("workload.volumes_awaiting_decision");
        request.Fingerprint.Parameters.Should().Contain(new KeyValuePair<string, string>("volumeId", volume.Id.ToString("D")));
        request.Severity.Should().Be(IssueSeverity.Warning);
        request.Payload.Message.Should().Contain("retained-state");
    }

    [Fact]
    public async Task A_volume_claimed_by_a_restore_is_not_awaiting_a_decision()
    {
        var volume = RetainedVolume.Record(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), "zwave", "bridge", "state",
            "retained-state", "1Gi", VolumeCriticality.Critical, "network state", WorkloadProviderId.Parse("kubernetes"),
            RetainedVolumeSchemeId.Parse("kubernetes"), Guid.NewGuid(), Guid.NewGuid(), Now);
        volume.TryClaimForRestore(Guid.NewGuid());
        retainedVolumes.ListActiveAsync(Arg.Any<CancellationToken>()).Returns([volume]);

        await Reconcile().ReconcileAsync();

        await alerts.DidNotReceive().RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == "workload.volumes_awaiting_decision"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_volume_alert_clears_when_the_volume_leaves_the_active_list()
    {
        var volume = RetainedVolume.Record(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), "zwave", "bridge", "state",
            "retained-state", "1Gi", VolumeCriticality.Critical, "network state", WorkloadProviderId.Parse("kubernetes"),
            RetainedVolumeSchemeId.Parse("kubernetes"), Guid.NewGuid(), Guid.NewGuid(), Now);
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["workload.volumes_awaiting_decision"],
            new Dictionary<string, string?> { ["volumeId"] = volume.Id.ToString("D") });
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, null)]);

        await Reconcile().ReconcileAsync();

        await alerts.Received(1).ClearAsync(fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>());
    }






    [Fact]
    public async Task An_open_alert_of_the_withdrawn_roll_kind_is_cleared_whatever_its_metadata_says()
    {
        openAlerts.ListOpenAsync(Arg.Is<IReadOnlyCollection<string>>(kinds => kinds.Contains("plugin.roll_incomplete")), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef("roll-row", "plugin.roll_incomplete", new Dictionary<string, string>(), "not-json")]);

        await Reconcile().ReconcileAsync();

        await alerts.Received(1).ClearAsync("roll-row", Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_read_failure_clears_no_open_alerts()
    {
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["cluster.boot_failing"],
            new Dictionary<string, string?> { ["replica"] = "reeve-2" });
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, null)]);
        bootStates.ReadAllAsync(Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<ReplicaBootStateRow>>>(
            _ => throw new InvalidOperationException("database unavailable"));

        await Reconcile().ReconcileAsync();

        await alerts.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_replica_with_no_failures_does_not_raise_a_boot_alert()
    {
        bootStates.ReadAllAsync(Arg.Any<CancellationToken>()).Returns([new ReplicaBootStateRow("reeve-2", 0, null, Now, null)]);

        await Reconcile().ReconcileAsync();

        await alerts.DidNotReceive().RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private ClusterWorkloadAlertReconciler Reconcile() => new(bootStates, retainedVolumes, alerts, openAlerts, clock,
        NullLogger<ClusterWorkloadAlertReconciler>.Instance);

    private async Task<AlertRaiseRequest> Raised(string kind)
    {
        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == kind),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        return alerts.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<AlertRaiseRequest>()
            .Single(request => request.Fingerprint.Kind == kind);
    }
}
