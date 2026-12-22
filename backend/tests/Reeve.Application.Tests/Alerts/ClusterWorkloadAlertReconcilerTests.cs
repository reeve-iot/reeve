using AwesomeAssertions;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Application.Tests.Alerts;

public sealed class ClusterWorkloadAlertReconcilerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly IRetainedVolumeService retainedVolumes = Substitute.For<IRetainedVolumeService>();
    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();
    private readonly IOpenAlertReader openAlerts = Substitute.For<IOpenAlertReader>();
    private readonly IWorkloadUpdateReadService updates = Substitute.For<IWorkloadUpdateReadService>();
    private readonly IPluginRollAlertClearer rollAlerts = Substitute.For<IPluginRollAlertClearer>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public ClusterWorkloadAlertReconcilerTests()
    {
        clock.UtcNow.Returns(Now);
        retainedVolumes.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<RetainedVolume>());
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<OpenAlertRef>());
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

    [Theory]
    [InlineData("Completed")]
    [InlineData("Abandoned")]
    [InlineData("RolledBack")]
    [InlineData("RollbackFailed")]
    public async Task A_roll_alert_clears_when_its_intent_is_terminal(string outcome)
    {
        var intentId = Guid.NewGuid();
        var fingerprint = RollAlert();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, RollMetadata(intentId))]);
        updates.GetIntentAsync(intentId, Arg.Any<CancellationToken>()).Returns(Intent(intentId, outcome, true));

        await Reconcile().ReconcileAsync();

        await rollAlerts.Received(1).ClearRollAsync(
            Arg.Is<Guid>(id => id.ToString("D") == fingerprint.Parameters["pluginInstanceId"]),
            "workload.controller.module_swap_incomplete", intentId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_roll_alert_is_held_when_its_intent_read_fails()
    {
        var intentId = Guid.NewGuid();
        var fingerprint = RollAlert();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, RollMetadata(intentId))]);
        updates.GetIntentAsync(intentId, Arg.Any<CancellationToken>()).Returns<Task<WorkloadUpdateIntentResponse?>>(
            _ => throw new InvalidOperationException("database unavailable"));

        await Reconcile().ReconcileAsync();

        await rollAlerts.DidNotReceive().ClearRollAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_roll_alert_with_an_unknown_intent_is_held()
    {
        var intentId = Guid.NewGuid();
        var fingerprint = RollAlert();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, RollMetadata(intentId))]);
        updates.GetIntentAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadUpdateIntentResponse?)null);

        await Reconcile().ReconcileAsync();

        await rollAlerts.DidNotReceive().ClearRollAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json")]
    [InlineData("{\"intentId\":\"not-a-guid\"}")]
    public async Task A_roll_alert_with_a_missing_or_unreadable_intent_is_held(string? metadata)
    {
        var fingerprint = RollAlert();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, metadata)]);

        await Reconcile().ReconcileAsync();

        await rollAlerts.DidNotReceive().ClearRollAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_roll_alert_for_an_active_intent_is_held()
    {
        var intentId = Guid.NewGuid();
        var fingerprint = RollAlert();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, RollMetadata(intentId))]);
        updates.GetIntentAsync(intentId, Arg.Any<CancellationToken>()).Returns(Intent(intentId, "InProgress", false));

        await Reconcile().ReconcileAsync();

        await rollAlerts.DidNotReceive().ClearRollAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_read_failure_clears_no_open_alerts()
    {
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["workload.volumes_awaiting_decision"],
            new Dictionary<string, string?> { ["volumeId"] = Guid.NewGuid().ToString("D") });
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, null)]);
        retainedVolumes.ListActiveAsync(Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<RetainedVolume>>>(
            _ => throw new InvalidOperationException("database unavailable"));

        await Reconcile().ReconcileAsync();

        await alerts.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    private ClusterWorkloadAlertReconciler Reconcile() => new(retainedVolumes, alerts, openAlerts, updates, rollAlerts, clock,
        NullLogger<ClusterWorkloadAlertReconciler>.Instance);

    private static AlertFingerprint RollAlert() => AlertFingerprint.Create(AlertKindCatalog.All["plugin.roll_incomplete"],
        new Dictionary<string, string?> { ["pluginInstanceId"] = RollInstance.ToString("D"), ["workload"] = "controller" });

    private static readonly Guid RollInstance = Guid.NewGuid();
    private static string RollMetadata(Guid intentId) => JsonSerializer.Serialize(new { intentId });

    private static WorkloadUpdateIntentResponse Intent(Guid id, string outcome, bool terminal) => new()
    {
        Id = id,
        GroupInstanceId = Guid.NewGuid(),
        ToVersion = "2.0.0",
        Phase = outcome,
        CurrentStage = null,
        Direction = "Forward",
        Outcome = outcome,
        IsTerminal = terminal,
        CreatedAtUtc = Now,
        PhaseEnteredAtUtc = Now,
    };

    private async Task<AlertRaiseRequest> Raised(string kind)
    {
        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == kind),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        return alerts.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<AlertRaiseRequest>()
            .Single(request => request.Fingerprint.Kind == kind);
    }
}
